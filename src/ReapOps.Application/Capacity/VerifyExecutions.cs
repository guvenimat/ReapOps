using ReapOps.Application.Approvals;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;
using ReapOps.Domain.Slos;

namespace ReapOps.Application.Capacity;

public sealed class VerificationOptions
{
    public static readonly TimeSpan MinWindow = TimeSpan.FromMinutes(5);

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);
    public int IntervalSeconds { get; set; } = 15;

    public TimeSpan EffectiveWindow => Window < MinWindow ? MinWindow : Window;
}

public sealed record VerificationRunResult(int Started, int Decided, IReadOnlyList<string> Errors);

public sealed class VerifyExecutions(IExecutionReader executions, IExecutionStore store, IIncidentReader incidents, IMetricsReader metrics,
    IProposalReader proposals, IProposalStore proposalStore, INotifier notifier, IClock clock, MonitoringOptions monitoring, ApprovalOptions approvals,
    VerificationOptions options)
{
    const int RecentIncidents = 200;
    const string SloPrefix = "slo_burn:";
    static readonly TimeSpan MinBurnWindow = TimeSpan.FromMinutes(5);

    public async Task<VerificationRunResult> RunAsync(CancellationToken ct)
    {
        int started = 0, decided = 0;
        var errors = new List<string>();
        foreach (var e in await executions.ToVerifyAsync(ct))
        {
            if (!VerificationRules.Verifies(e.Kind)) continue;
            var now = clock.UtcNow;
            try
            {
                if (e.Verification is not { } v)
                {
                    if (ExecutionVerification.Start(now, options.EffectiveWindow, e.ExpiresAt) is { } start
                        && await store.SaveVerificationAsync(e with { Verification = start }, now, Proposal.Verifier, ct)) started++;
                    continue;
                }
                if (await incidents.GetAsync(e.IncidentId, ct) is not { } incident) continue;
                if (await JudgeAsync(e, v, incident, now, ct) is not { } verdict) continue;
                var result = v.Decide(verdict.Status, verdict.Detail, now);
                if (result.Failed) result = result with { FollowUpProposalId = await ProposeEndAsync(e, incident, now, ct) };
                if (!await store.SaveVerificationAsync(e with { Verification = result }, now, Proposal.Verifier, ct)) continue;
                decided++;
                if (result.Failed) await NotifyAsync(e, result, incident, errors, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or DomainException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                errors.Add($"proposal {e.ProposalId}: {ex.Message}");
            }
        }
        return new VerificationRunResult(started, decided, errors);
    }

    async Task<(VerificationStatus Status, string Detail)?> JudgeAsync(Execution e, ExecutionVerification v, Incident incident, DateTime now, CancellationToken ct)
    {
        if (e.IsTerminal && e.UpdatedAt < v.EndsAt)
            return (VerificationStatus.Inconclusive, $"the change ended before the window did: {e.Message}");
        var fingerprint = incident.Fingerprint.ToString();
        var escalations = (await incidents.TimelineAsync(incident.Id, ct)).Where(t => t.Kind == "escalated").Select(t => t.At).ToList();
        var others = (await incidents.ListAsync(null, RecentIncidents, ct)).Where(i => i.Service == incident.Fingerprint.Service)
            .Select(i => new OtherIncident(i.Fingerprint, Fingerprint.Parse(i.Fingerprint).Kind, i.Title, i.OpenedAt, i.ResolvedAt)).ToList();
        var burn = now >= v.EndsAt ? await RecentBurnAsync(incident.Fingerprint, v, ct) : null;
        return VerificationRules.Judge(v, new SignalReading(fingerprint, incident.ClearedAt, incident.ResolvedAt, escalations, others, burn), now);
    }

    async Task<RecentBurn?> RecentBurnAsync(Fingerprint fingerprint, ExecutionVerification v, CancellationToken ct)
    {
        if (!fingerprint.Kind.StartsWith(SloPrefix, StringComparison.Ordinal)) return null;
        var definition = monitoring.Services.FirstOrDefault(s => s.Name == fingerprint.Service)?.Slos.FirstOrDefault(s => s.Name == fingerprint.Key);
        if (definition is null) return null;
        var quiet = v.EndsAt - v.QuietFrom;
        var window = TimeSpan.FromMinutes(Math.Floor((quiet < MinBurnWindow ? MinBurnWindow : quiet).TotalMinutes));
        var ratio = await metrics.ScalarAsync(PromWindow.Render(definition.ErrorRatioQuery, window), v.EndsAt, ct);
        double? rate = ratio is { } r && double.IsFinite(r) ? Slo.Create(definition.Name, definition.Objective).BurnRate(r) : null;
        return new RecentBurn(rate, BurnRatePolicy.Default.Min(w => w.Threshold), window);
    }

    async Task<Guid?> ProposeEndAsync(Execution e, Incident incident, DateTime now, CancellationToken ct)
    {
        if (!VerificationRules.ProposesEnd(e.Kind) || e.Status != ExecutionStatus.Applied || e.OverrideRef is not { } reference) return null;
        if (!incident.IsActive || e.ExpiresAt <= now) return null;
        var proposal = Proposal.Create(Guid.CreateVersion7(now), incident.Id, null, ActionCatalog.EndCapacityOverride,
            new Dictionary<string, string> { ["override"] = reference }, Proposal.Verifier, approvals.Policy(), now);
        var pending = (await proposals.ForIncidentAsync(incident.Id, ct)).FirstOrDefault(p => p.Status == ProposalStatus.Pending && p.Hash == proposal.Hash);
        if (pending is not null) return pending.Id;
        await proposalStore.SaveAsync(proposal, ct);
        return proposal.Id;
    }

    async Task NotifyAsync(Execution e, ExecutionVerification v, Incident incident, List<string> errors, CancellationToken ct)
    {
        var outcome = v.Status == VerificationStatus.Worse ? "things got worse after the change" : "the change did not help";
        var next = e.PullRequestUrl is { } url
            ? $"ReapOps has not proposed anything further. The change is permanent until someone reverts the pull request: {url}"
            : v.FollowUpProposalId is null
            ? "ReapOps has not proposed anything further; the change stays in place until it expires or someone ends it."
            : $"ReapOps proposed {ActionCatalog.EndCapacityOverride} for {e.OverrideRef}. Nothing happens until someone approves it in the console.";
        var body = $"""
            {e.Kind} on {e.Target}: {outcome}.

            Incident: {incident.Title}
            Result: {v.Detail}

            {next}

            Review it in the console after signing in: {approvals.ConsoleUrl.TrimEnd('/')}/#/incidents/{incident.Id}
            Approving is only possible from the console; this message cannot approve anything.
            """;
        try
        {
            await notifier.NotifyAsync(new Notification(incident.Id, "verification", incident.Severity, incident.Fingerprint.Service,
                $"[verification] {incident.Fingerprint.Service}: {e.Kind} {ExecutionVerification.Name(v.Status).Replace('_', ' ')}", body), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add($"notify {e.ProposalId}: {ex.Message}");
        }
    }
}
