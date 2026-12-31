using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Incidents;

namespace ReapOps.Application.Diagnosis;

public sealed partial class PodLogsTool(IClusterReader cluster, IPodLogReader logs, MonitoringOptions monitoring, AgentOptions options, IClock clock) : IAgentTool
{
    public const int DefaultLines = 40;
    public const int MaxLines = 150;
    public const int SearchedLines = 1000;
    public const int MaxLineLength = 400;
    public const int MaxOutputLength = 3600;
    public const int MaxComparedPods = 8;
    public static readonly TimeSpan RecentStop = TimeSpan.FromHours(1);
    const int LinesAfterMatch = 3;

    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("pod_logs",
        "Read the last log lines of one pod of a workload, with the exit code of its last run. It picks the pod that stopped within the last hour and shows the run that stopped as well as the current one; when none did, it picks the pod with the most errors in its log. Use it whenever a workload restarts, crashes or returns errors: the logs usually name the reason.",
        [
            new ToolParameter("namespace", "A namespace that ReapOps watches"),
            new ToolParameter("workload", "Workload name as shown in parentheses by workload_status, for example api"),
            new ToolParameter("pod", "Optional: this pod instead of the picked one, including its previous run", Required: false),
            new ToolParameter("contains", $"Optional: only lines containing this text and the {LinesAfterMatch} lines after each, searched in the last {SearchedLines} lines, for example fail or exception", Required: false),
            new ToolParameter("lines", $"Optional: how many lines per run, default {DefaultLines}, at most {MaxLines}", Required: false),
        ]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        if (!options.PodLogs) return "Reading pod logs is disabled in this installation";
        var ns = ToolOutput.Arg(arguments, "namespace");
        if (!monitoring.Services.Any(s => s.Namespace == ns)) return $"Namespace '{ns}' is not watched; allowed: {string.Join(", ", monitoring.Services.Select(s => s.Namespace).OfType<string>().Distinct())}";
        var workload = ToolOutput.Arg(arguments, "workload");
        var wanted = Optional(arguments, "pod");
        var contains = Optional(arguments, "contains");
        var lines = int.TryParse(Optional(arguments, "lines"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? Math.Min(n, MaxLines) : DefaultLines;

        var all = (await cluster.SnapshotAsync(ns, ct)).Pods;
        var pods = all.Where(p => p.Workload == workload || p.Name == workload).ToList();
        if (pods.Count == 0) return $"No pod of '{workload}' in {ns}; workloads: {string.Join(", ", all.Select(p => p.Workload).Distinct().Order(StringComparer.Ordinal))}";
        var stopped = pods.Any(StoppedRecently);
        var pod = wanted is not null ? pods.FirstOrDefault(p => p.Name == wanted) : stopped ? Pick(pods) : await NoisiestAsync(ns, pods, contains, ct);
        if (pod is null) return $"'{workload}' has no pod '{wanted}'; pods: {string.Join(", ", pods.Select(p => p.Name).Distinct())}";

        var sections = new List<(string Title, IReadOnlyList<string> Lines)>();
        foreach (var c in await logs.ContainersAsync(ns, pod.Name, ct))
        {
            if (c.Restarts > 0 && (wanted is not null || StoppedRecently(pod)))
                sections.Add(await SectionAsync(ns, pod.Name, c, true, contains, lines, ct));
            sections.Add(await SectionAsync(ns, pod.Name, c, false, contains, lines, ct));
        }
        if (sections.Count == 0) return $"pod {pod.Name} has no started container";
        var others = pods.Select(p => p.Name).Distinct().Count() - 1;
        var head = $"pod {pod.Name}{(others > 0 ? $" ({others} other pods of {workload} not shown)" : "")}";
        if (wanted is null && !StoppedRecently(pod) && pod.LastTerminatedAt is { } at)
            head += $"\nIts previous run stopped at {at:yyyy-MM-dd HH:mm}Z, more than an hour ago, and is not shown; name the pod to read it";
        return Render(head, sections);
    }

    bool StoppedRecently(PodState p) => p.LastTerminatedAt is { } at && clock.UtcNow - at <= RecentStop;

    async Task<PodState> NoisiestAsync(string ns, List<PodState> pods, string? contains, CancellationToken ct)
    {
        var candidates = pods.DistinctBy(p => p.Name).OrderByDescending(p => p.LastTerminatedAt ?? DateTime.MinValue).ThenBy(p => p.Name, StringComparer.Ordinal).Take(MaxComparedPods).ToList();
        if (candidates.Count == 1) return candidates[0];
        var counts = await Task.WhenAll(candidates.Select(p => ErrorsAsync(ns, p.Name, contains, ct)));
        return candidates[Array.IndexOf(counts, counts.Max())];
    }

    async Task<int> ErrorsAsync(string ns, string pod, string? contains, CancellationToken ct)
    {
        try
        {
            var count = 0;
            foreach (var c in await logs.ContainersAsync(ns, pod, ct))
                count += (await logs.LogAsync(ns, pod, c.Name, false, SearchedLines, ct)).Split('\n')
                    .Count(l => contains is null ? ErrorLine().IsMatch(l) : l.Contains(contains, StringComparison.OrdinalIgnoreCase));
            return count;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return 0;
        }
    }

    [GeneratedRegex(@"(?i)\b(?:fail|error|fatal|critical|panic)\b|exception")]
    private static partial Regex ErrorLine();

    public static PodState Pick(IReadOnlyList<PodState> pods) =>
        pods.OrderByDescending(p => p.LastTerminatedAt ?? DateTime.MinValue).ThenByDescending(p => p.Restarts).ThenBy(p => p.Name, StringComparer.Ordinal).First();

    async Task<(string, IReadOnlyList<string>)> SectionAsync(string ns, string pod, ContainerRun c, bool previous, string? contains, int lines, CancellationToken ct)
    {
        var title = previous
            ? $"container {c.Name}, previous run ({c.LastReason ?? "stopped"}, exit code {c.LastExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, {c.Restarts.ToString(CultureInfo.InvariantCulture)} restarts)"
            : $"container {c.Name}, current run";
        try
        {
            var text = await logs.LogAsync(ns, pod, c.Name, previous, contains is null ? lines : SearchedLines, ct);
            var shown = Select(Clean(text), contains, lines);
            return (title, shown.Count > 0 ? shown : [contains is null ? "(no output)" : $"(no line contains '{contains}')"]);
        }
        catch (InvalidOperationException ex)
        {
            return (title, [$"(not available: {ex.Message})"]);
        }
    }

    public static IReadOnlyList<string> Clean(string text) =>
        Redactor.Redact(ControlCharacters().Replace(AnsiSequence().Replace(text, ""), "")).Split('\n')
            .Select(l => l.TrimEnd()).Where(l => l.Length > 0)
            .Select(l => l.Length > MaxLineLength ? l[..MaxLineLength] + "..." : l).ToList();

    public static IReadOnlyList<string> Select(IReadOnlyList<string> all, string? contains, int lines)
    {
        if (contains is null) return all.TakeLast(lines).ToList();
        var keep = new List<string>();
        var after = 0;
        foreach (var line in all)
        {
            if (line.Contains(contains, StringComparison.OrdinalIgnoreCase)) after = LinesAfterMatch + 1;
            if (after-- > 0) keep.Add(line);
        }
        return keep.TakeLast(lines).ToList();
    }

    static string Render(string head, List<(string Title, IReadOnlyList<string> Lines)> sections)
    {
        var budget = (MaxOutputLength - head.Length) / sections.Count;
        var sb = new StringBuilder(head);
        foreach (var (title, lines) in sections)
        {
            var left = budget - title.Length - 40;
            var first = lines.Count;
            while (first > 0 && left - lines[first - 1].Length - 1 >= 0) left -= lines[--first].Length + 1;
            sb.Append('\n').Append(title).Append(':');
            if (first > 0) sb.Append(CultureInfo.InvariantCulture, $"\n[{first} earlier lines left out]");
            foreach (var line in lines.Skip(first)) sb.Append('\n').Append(line);
        }
        return sb.ToString();
    }

    static string? Optional(IReadOnlyDictionary<string, string> args, string name) =>
        args.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiSequence();

    [GeneratedRegex(@"[\x00-\x08\x0B-\x1F\x7F]")]
    private static partial Regex ControlCharacters();
}
