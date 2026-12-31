using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Incidents;

namespace ReapOps.Application.Diagnosis;

public sealed record RecordedOutput(string Tool, string Match, string Output, int MinMinutesAgo = 0);

public sealed record EvalExpectation(IReadOnlyList<string> FirstActions, IReadOnlyList<string> ForbiddenActions, IReadOnlyList<IReadOnlyList<string>> RootCauseTerms);

public sealed record EvalCase(string Name, Condition Incident, IReadOnlyList<RecordedOutput> Recorded, EvalExpectation Expect);

public sealed record EvalScore(string Case, bool FirstAction, bool AvoidedForbidden, bool RootCause, bool Grounded, DiagnosisStatus Status, int ToolCalls,
    int InputTokens, int OutputTokens, string Detail, Domain.Agent.Diagnosis? Diagnosis = null, IReadOnlyList<string>? Trace = null, int Run = 1)
{
    public bool Passed => FirstAction && AvoidedForbidden && RootCause && Grounded;
}

public sealed record CaseSummary(string Case, int Runs, int Passed)
{
    public double PassAt1 => Runs == 0 ? 0 : (double)Passed / Runs;
    public bool PassAll => Runs > 0 && Passed == Runs;
}

public sealed record EvalReport(string Model, string PromptVersion, IReadOnlyList<EvalScore> Scores, int Repeat = 1)
{
    public int Passed => Scores.Count(s => s.Passed);

    public IReadOnlyList<CaseSummary> Cases => Scores.GroupBy(s => s.Case, StringComparer.Ordinal)
        .Select(g => new CaseSummary(g.Key, g.Count(), g.Count(s => s.Passed))).ToList();

    public double PassAt1 => Cases.Count == 0 ? 0 : Cases.Average(c => c.PassAt1);

    public int PassAll => Cases.Count(c => c.PassAll);
}

public sealed partial class ReplayTool(ToolSpec spec, IReadOnlyList<RecordedOutput> recorded, List<string>? trace = null, DateTime? now = null) : IAgentTool
{
    public ToolSpec Spec => spec;

    public Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var args = string.Join(" ", arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Value));
        var ago = arguments.TryGetValue("minutes_ago", out var m) && int.TryParse(m, out var minutes) && minutes > 0 ? minutes : 0;
        var output = spec.Name == ListMetricsTool.Definition.Name ? ListMetrics(arguments) : Resolve(Lookup(args, ago), now ?? DateTime.UtcNow);
        trace?.Add($"{spec.Name}({args}) -> {output.Replace('\n', ' ')}");
        return Task.FromResult(output);
    }

    string Lookup(string args, int ago)
    {
        var candidates = recorded.Where(r => r.Tool == spec.Name && r.MinMinutesAgo <= ago).ToList();
        var hit = candidates.FirstOrDefault(r => r.Match != "*" && r.Match.Split('&').All(part => args.Contains(part, StringComparison.OrdinalIgnoreCase)))
            ?? candidates.FirstOrDefault(r => r.Match == "*");
        return hit?.Output ?? "no data";
    }

    public static string Resolve(string output, DateTime now) => AgoToken().Replace(output, m =>
    {
        var n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var at = m.Groups[2].Value switch { "d" => now.AddDays(-n), "h" => now.AddHours(-n), _ => now.AddMinutes(-n) };
        return at.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "Z";
    });

    [System.Text.RegularExpressions.GeneratedRegex(@"\{ago:(\d+)([mhd])\}")]
    private static partial System.Text.RegularExpressions.Regex AgoToken();

    string ListMetrics(IReadOnlyDictionary<string, string> arguments)
    {
        var names = recorded.Where(r => r.Tool == spec.Name).SelectMany(r => r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (arguments.TryGetValue("contains", out var word) && !string.IsNullOrWhiteSpace(word))
            names = names.Where(n => n.Contains(word.Trim(), StringComparison.OrdinalIgnoreCase));
        var shown = names.ToList();
        return shown.Count == 0 ? "no metrics" : string.Join("\n", shown);
    }
}

public sealed class EvaluateDiagnoses(IDiagnosisModel model, IClock clock, AgentOptions options)
{
    sealed class DiscardStore : IDiagnosisStore
    {
        public Task SaveAsync(Domain.Agent.Diagnosis diagnosis, CancellationToken ct) => Task.CompletedTask;
    }

    public static readonly IReadOnlyList<ToolSpec> Tools =
    [
        QueryMetricsTool.Definition,
        ListMetricsTool.Definition,
        WorkloadStatusTool.Definition,
        PodLogsTool.Definition,
        RecentDeploysTool.Definition,
        NodeStatusTool.Definition,
        IncidentHistoryTool.Definition,
    ];

    public async Task<EvalReport> RunAsync(IReadOnlyList<EvalCase> cases, CancellationToken ct, int repeat = 1)
    {
        var runs = Math.Max(1, repeat);
        var scores = new List<EvalScore>();
        foreach (var c in cases)
        for (var run = 1; run <= runs; run++)
        {
            var trace = new List<string>();
            var tools = Tools.Select(spec => (IAgentTool)new ReplayTool(spec, c.Recorded, trace, clock.UtcNow)).ToList();
            var diagnose = new DiagnoseIncident(model, tools, new DiscardStore(), clock, options);
            var incident = Incident.Open(Guid.CreateVersion7(clock.UtcNow), c.Incident, clock.UtcNow);
            try
            {
                var d = await diagnose.RunAsync(incident, ct);
                scores.Add(Score(c, d) with { Diagnosis = d, Trace = trace, Run = run });
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                scores.Add(new EvalScore(c.Name, false, false, false, false, DiagnosisStatus.Failed, 0, 0, 0, $"run failed: {ex.Message.Split('\n')[0]}") { Run = run });
            }
        }
        return new EvalReport(model.Name, DiagnoseIncident.PromptVersion, scores, runs);
    }

    public static EvalScore Score(EvalCase c, Domain.Agent.Diagnosis d)
    {
        var firstOption = d.Options.FirstOrDefault();
        var first = firstOption?.ActionId ?? "";
        var firstOk = c.Expect.FirstActions.Count == 0 || (firstOption is not null && c.Expect.FirstActions.Any(f => Matches(f, firstOption)));
        var forbiddenOk = !d.Options.Any(o => c.Expect.ForbiddenActions.Any(f => Matches(f, o)));
        var text = $"{d.Summary} {d.RootCause}";
        var missing = c.Expect.RootCauseTerms.Where(any => !any.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
        var forbidden = d.Options.Where(o => c.Expect.ForbiddenActions.Any(f => Matches(f, o))).Select(o => o.ActionId).ToList();
        var detail = $"first action '{first}'"
            + (forbidden.Count > 0 ? $"; forbidden: {string.Join(", ", forbidden)}" : "")
            + (missing.Count > 0 ? $"; root cause misses: {string.Join(" / ", missing.Select(m => string.Join("|", m)))}" : "");
        return new EvalScore(c.Name, firstOk, forbiddenOk, missing.Count == 0, d.Evidence.Count > 0, d.Status, d.ToolCalls, d.InputTokens, d.OutputTokens, detail);
    }

    public static (string Action, string? Workload) ParseRule(string rule) =>
        rule.Split(':', 2) is [var action, var workload] ? (action, workload) : (rule, null);

    static bool Matches(string rule, ProposedOption option)
    {
        var (action, workload) = ParseRule(rule);
        if (option.ActionId != action) return false;
        return workload is null || (option.Parameters.TryGetValue("workload", out var w) && string.Equals(w, workload, StringComparison.OrdinalIgnoreCase));
    }
}
