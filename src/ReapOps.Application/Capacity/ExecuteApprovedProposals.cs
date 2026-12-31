using ReapOps.Application.Approvals;
using ReapOps.Application.GitOps;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;

namespace ReapOps.Application.Capacity;

public interface ICapacityOverrideCreator
{
    Task<bool> CreateAsync(CapacityOverride o, CancellationToken ct);
    Task<bool> DeleteAsync(string @namespace, string name, CancellationToken ct);
}

public interface IExecutionReader
{
    Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken ct);
    Task<Execution?> GetAsync(Guid proposalId, CancellationToken ct);
    Task<IReadOnlyList<Execution>> OpenAsync(CancellationToken ct);
    Task<IReadOnlyList<Execution>> ToVerifyAsync(CancellationToken ct);
    Task<IReadOnlyList<Execution>> ForIncidentAsync(Guid incidentId, CancellationToken ct);
}

public interface IExecutionStore
{
    Task SaveAsync(Execution execution, string actor, CancellationToken ct);
    Task<bool> SaveVerificationAsync(Execution execution, DateTime at, string actor, CancellationToken ct);
}

public sealed class ExecutionOptions
{
    public TimeSpan MaxDelayAfterApproval { get; set; } = TimeSpan.FromMinutes(15);
    public int IntervalSeconds { get; set; } = 15;
}

public sealed record ExecutionRunResult(int Created, int Changed, IReadOnlyList<string> Errors);

public sealed class ExecuteApprovedProposals(IExecutionReader executions, IExecutionStore store, IProposalReader proposals, IExecutionGate gate,
    ICapacityOverrideCreator creator, ICapacityReader overrides, IClock clock, CapacityOptions capacity, ExecutionOptions options,
    IIncidentReader incidents, INotifier notifier, NodeRoomCheck? room = null, PullRequestExecutor? pullRequests = null, CodeFixes? codeFixes = null)
{
    public const string Actor = "reapops-executor";
    public const string Reverted = "capacity override reverted by someone else";
    public const string Unsupported = "no executor for this action yet; apply it by hand";

    public async Task<ExecutionRunResult> RunAsync(CancellationToken ct)
    {
        int created = 0, changed = 0;
        var errors = new List<string>();
        var enabled = await gate.IsExecutionEnabledAsync(ct);
        foreach (var id in await executions.CandidatesAsync(ct))
        {
            try
            {
                if (await proposals.GetAsync(id, ct) is not { Status: ProposalStatus.Approved } p) continue;
                var before = await executions.GetAsync(id, ct);
                var after = await DecideAsync(p, before, enabled, ct);
                if (after is null) continue;
                await store.SaveAsync(after, Actor, ct);
                if (after.Status == ExecutionStatus.Created) created++;
                else changed++;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                errors.Add($"proposal {id}: {ex.Message}");
            }
        }
        foreach (var e in await executions.OpenAsync(ct))
        {
            if (e.Kind == ActionCatalog.CodeFix) continue;
            if (e.PullRequestUrl is not null)
            {
                if (await FollowPullRequestAsync(e, errors, ct)) changed++;
                continue;
            }
            if (e.OverrideRef?.Split('/') is not [var ns, var name]) continue;
            try
            {
                var (status, message) = Execution.Mirror(await overrides.OverrideAsync(ns, name, ct));
                if (status == e.Status && (message is null || message == e.Message)) continue;
                var reverted = e.Status == ExecutionStatus.Applied && status == ExecutionStatus.Failed;
                if (reverted) message = $"{Reverted}: {message}";
                var saved = e with { Status = status, Message = message ?? e.Message, UpdatedAt = clock.UtcNow };
                await store.SaveAsync(saved, Actor, ct);
                changed++;
                if (reverted) await NotifyRevertedAsync(saved, ct, errors);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                errors.Add($"{e.OverrideRef}: {ex.Message}");
            }
        }
        return new ExecutionRunResult(created, changed, errors);
    }

    async Task<bool> FollowPullRequestAsync(Execution e, List<string> errors, CancellationToken ct)
    {
        try
        {
            if (pullRequests is not { IsConfigured: true } || await pullRequests.FollowAsync(e, ct) is not { } step) return false;
            if (step.Status == e.Status && step.Message == e.Message) return false;
            await store.SaveAsync(e with { Status = step.Status, Message = step.Message, UpdatedAt = clock.UtcNow }, Actor, ct);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            errors.Add($"{e.PullRequestUrl}: {ex.Message}");
            return false;
        }
    }

    async Task NotifyRevertedAsync(Execution e, CancellationToken ct, List<string> errors)
    {
        var incident = await incidents.GetAsync(e.IncidentId, ct);
        var service = incident?.Fingerprint.Service ?? e.Target ?? "capacity";
        var body = $"""
            The capacity override {e.OverrideRef} on {e.Target} was reverted by someone else while it was applied.

            {e.Message}

            ReapOps did not fight the change: nothing was restored and the autoscaler annotations were left for a human.
            Check who changed the autoscaler (for example an Argo CD sync without RespectIgnoreDifferences) before proposing again.
            Proposal hash: {e.ProposalHash[..12]}
            """;
        try
        {
            await notifier.NotifyAsync(new Notification(e.IncidentId, "capacity", incident?.Severity ?? Domain.Incidents.Severity.Warning, service,
                $"[capacity] {e.Target}: {Reverted}", body), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add($"notify {e.OverrideRef}: {ex.Message}");
        }
    }

    async Task<Execution> EndAsync(Proposal p, Func<ExecutionStatus, string, string?, string?, DateTime?, Execution> with, CancellationToken ct)
    {
        var (ns, name, error) = Execution.ParseOverrideRef(p.Parameters.GetValueOrDefault("override"), capacity.Namespaces);
        if (error is not null) return with(ExecutionStatus.Failed, error, null, null, null);
        var reference = $"{ns}/{name}";
        if (await overrides.OverrideAsync(ns!, name!, ct) is not { } existing)
            return with(ExecutionStatus.Applied, $"override {reference} no longer exists; nothing to end", null, null, null);
        if (existing.Spec.ProposalHash is null)
            return with(ExecutionStatus.Failed, $"override {reference} was not created by ReapOps; end it by hand", existing.HpaKey, null, null);
        var deleted = await creator.DeleteAsync(ns!, name!, ct);
        return with(ExecutionStatus.Applied, deleted
            ? $"override {reference} deleted; the controller restores the original ceiling of {existing.HpaKey}"
            : $"override {reference} was already gone", existing.HpaKey, null, null);
    }

    async Task<Execution?> DecideAsync(Proposal p, Execution? before, bool enabled, CancellationToken ct)
    {
        var now = clock.UtcNow;
        Execution With(ExecutionStatus status, string message, string? target = null, string? overrideRef = null, DateTime? expiresAt = null) =>
            new(p.Id, p.IncidentId, p.Hash, p.ActionId, target ?? before?.Target, overrideRef, status, message, expiresAt, before?.CreatedAt ?? now, now);

        var viaPullRequest = pullRequests?.Supports(p.ActionId) == true;
        var byAgent = p.ActionId == ActionCatalog.CodeFix && codeFixes is { IsConfigured: true };
        if (!viaPullRequest && !byAgent && p.ActionId is not (ActionCatalog.RaiseMaxReplicas or ActionCatalog.EndCapacityOverride))
            return before is null ? With(ExecutionStatus.Unsupported, Unsupported) : null;
        if (!enabled)
            return before?.Status == ExecutionStatus.Held ? null : With(ExecutionStatus.Held, "execution is disabled by the kill switch; it will run when it is enabled again");
        if (Proposal.ComputeHash(p.IncidentId, p.ActionId, p.Parameters) != p.Hash)
            return With(ExecutionStatus.Failed, "integrity: the stored proposal no longer matches its hash");
        var approvedAt = p.ClosedAt ?? p.Approvals.LastOrDefault()?.At ?? p.CreatedAt;
        if (now - approvedAt > options.MaxDelayAfterApproval)
            return With(ExecutionStatus.Expired,
                $"approved at {approvedAt:yyyy-MM-dd HH:mm:ss} UTC, more than {options.MaxDelayAfterApproval.TotalMinutes:0.#} minutes ago; approve it again");
        if (p.ActionId == ActionCatalog.EndCapacityOverride) return await EndAsync(p, With, ct);
        if (byAgent) return With(ExecutionStatus.Created, CodeFixes.Accepted);
        if (viaPullRequest)
        {
            var step = await pullRequests!.OpenAsync(p, ct);
            return With(step.Status, step.Message, step.Target) with { PullRequestUrl = step.Url };
        }
        var (target, error) = capacity.Limits().ResolveRaise(p.Parameters, capacity.Namespaces);
        if (target is null) return With(ExecutionStatus.Failed, error!);
        if (capacity.RequireNodeRoom && room is not null)
        {
            if (await overrides.HpaAsync(target.Namespace, target.Hpa, ct) is not { } hpa)
                return With(ExecutionStatus.Failed, $"the autoscaler {target.HpaKey} does not exist", target.HpaKey);
            var check = await room.CheckAsync(target, hpa, ct);
            if (!check.Fits) return With(ExecutionStatus.Failed, $"not enough room on the nodes: {check.Detail}", target.HpaKey);
        }
        var name = Execution.OverrideName(p.Hash);
        var expiresAt = now + target.Duration;
        var o = new CapacityOverride(target.Namespace, name, new OverrideSpec(target.Hpa, target.MaxReplicas, expiresAt, p.Id.ToString(), p.Hash,
            p.Approvals.Select(a => a.By).ToList(), $"proposal {p.Id} for incident {p.IncidentId}"), null, false, []);
        if (!await creator.CreateAsync(o, ct))
        {
            var existing = await overrides.OverrideAsync(o.Namespace, name, ct);
            if (existing is not null && existing.Spec.ProposalHash != p.Hash)
                return With(ExecutionStatus.Failed, $"integrity: {o.Ref} exists but belongs to another proposal");
            return With(ExecutionStatus.Created, $"override {o.Ref} already existed", target.HpaKey, o.Ref, existing?.Spec.ExpiresAt ?? expiresAt);
        }
        return With(ExecutionStatus.Created, $"override {o.Ref} created: maxReplicas {target.MaxReplicas} until {expiresAt:yyyy-MM-dd HH:mm} UTC",
            target.HpaKey, o.Ref, expiresAt);
    }
}
