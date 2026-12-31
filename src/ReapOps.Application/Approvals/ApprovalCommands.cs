using System.Globalization;
using ReapOps.Application.Diagnosis;
using ReapOps.Application.Ports;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;

namespace ReapOps.Application.Approvals;

public sealed record ProposalRequest(Guid? DiagnosisId, string ActionId, IReadOnlyDictionary<string, string> Parameters);

public sealed record CreatedProposal(Proposal Proposal, string? NotifyError, string? Warning = null);

public sealed class CreateProposal(IIncidentReader incidents, IDiagnosisReader diagnoses, IProposalReader proposals, IProposalStore store,
    INotifier notifier, IClock clock, ApprovalOptions options, Capacity.CapacityOptions capacity, Capacity.ICapacityReader? autoscalers = null,
    Capacity.NodeRoomCheck? room = null, GitOps.GitOpsOptions? gitOps = null)
{
    public async Task<CreatedProposal?> RunAsync(Guid incidentId, ProposalRequest request, string by, CancellationToken ct)
    {
        if (await incidents.GetAsync(incidentId, ct) is not { } incident) return null;
        if (!incident.IsActive) throw new DomainException("proposal.incident_resolved", "The incident is resolved; nothing can be proposed for it");
        if (request.DiagnosisId is { } diagnosisId && (await diagnoses.ForIncidentAsync(incidentId, ct)).All(d => d.Id != diagnosisId))
            throw new DomainException("proposal.diagnosis", "The diagnosis does not belong to this incident");
        var now = clock.UtcNow;
        var proposal = Proposal.Create(Guid.CreateVersion7(now), incidentId, request.DiagnosisId, request.ActionId, request.Parameters, by,
            options.Policy(), now);
        string? warning = null;
        if (proposal.ActionId == Domain.Agent.ActionCatalog.RaiseMaxReplicas)
        {
            var (target, invalid) = capacity.Limits().ResolveRaise(proposal.Parameters, capacity.Namespaces);
            if (invalid is not null) throw new DomainException("proposal.parameters", invalid);
            warning = await RoomWarningAsync(target!, ct);
        }
        if (proposal.ActionId == Domain.Agent.ActionCatalog.RaiseResources && gitOps is { IsEnabled: true }
            && Domain.GitOps.LimitRaise.Resolve(proposal.Parameters, gitOps.Targets(), capacity.Namespaces).Error is { } badLimit)
            throw new DomainException("proposal.parameters", badLimit);
        if (proposal.ActionId == Domain.Agent.ActionCatalog.TightenRateLimit && gitOps is { IsEnabled: true, RateLimits.IsEnabled: true }
            && Domain.GitOps.RateLimitCut.Resolve(proposal.Parameters, gitOps.RateLimits.Targets(), capacity.Namespaces).Error is { } badRate)
            throw new DomainException("proposal.parameters", badRate);
        if (proposal.ActionId == Domain.Agent.ActionCatalog.CodeFix && gitOps is { IsEnabled: true, CodeFix.IsEnabled: true }
            && proposal.Parameters.GetValueOrDefault("summary") is not { Length: >= 20 })
            throw new DomainException("proposal.parameters", "summary must say what is wrong in at least 20 characters; the agent works from it");
        if (proposal.ActionId == Domain.Agent.ActionCatalog.EndCapacityOverride
            && Domain.Capacity.Execution.ParseOverrideRef(proposal.Parameters.GetValueOrDefault("override"), capacity.Namespaces).Error is { } badRef)
            throw new DomainException("proposal.parameters", badRef);
        if ((await proposals.ForIncidentAsync(incidentId, ct)).Any(p => p.Status == ProposalStatus.Pending && p.Hash == proposal.Hash))
            throw new DomainException("proposal.duplicate", "The same proposal is already waiting for a decision");
        await store.SaveAsync(proposal, ct);
        try
        {
            await notifier.NotifyAsync(Compose(incident, proposal, options.ConsoleUrl), ct);
            return new CreatedProposal(proposal, null, warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CreatedProposal(proposal, ex.Message, warning);
        }
    }

    async Task<string?> RoomWarningAsync(Domain.Capacity.RaiseTarget target, CancellationToken ct)
    {
        if (!capacity.RequireNodeRoom || room is null || autoscalers is null) return null;
        try
        {
            if (await autoscalers.HpaAsync(target.Namespace, target.Hpa, ct) is not { } hpa) return $"the autoscaler {target.HpaKey} was not found";
            var check = await room.CheckAsync(target, hpa, ct);
            return check.Fits ? null : $"not enough room on the nodes; the executor will refuse this raise unless room appears: {check.Detail}";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return $"could not check the room on the nodes: {ex.Message}";
        }
    }

    public static Notification Compose(Incident incident, Proposal p, string consoleUrl)
    {
        var url = $"{consoleUrl.TrimEnd('/')}/#/incidents/{incident.Id}";
        var parameters = string.Join("\n", p.Parameters.Select(kv => $"  {kv.Key} = {kv.Value}"));
        var body = $"""
            {p.CreatedBy} proposed {p.ActionId} for incident "{incident.Title}".

            Parameters:
            {parameters}

            Risk: {p.Risk.ToString().ToLowerInvariant()}
            Approvals needed: {p.RequiredApprovals.ToString(CultureInfo.InvariantCulture)}
            Expires: {p.ExpiresAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC
            Proposal hash: {p.Hash[..12]}

            Review it in the console after signing in: {url}
            Approving is only possible from the console; this message cannot approve anything.
            """;
        return new Notification(incident.Id, "proposal", incident.Severity, incident.Fingerprint.Service,
            $"[proposal] {incident.Fingerprint.Service}: {p.ActionId} needs approval", body);
    }
}

public sealed class ApproveProposal(IProposalReader reader, IProposalStore store, IIncidentReader incidents, IClock clock)
{
    public async Task<Proposal?> RunAsync(Guid id, Approver who, string hash, CancellationToken ct)
    {
        if (await reader.GetAsync(id, ct) is not { } proposal) return null;
        if (await ExpireIfIncidentResolvedAsync(proposal, incidents, store, clock.UtcNow, ct))
            throw new DomainException("proposal.incident_resolved", "The incident was resolved, so the proposal expired");
        if (proposal.RequiredApprovals > 1 && !who.NamedAccount)
            throw new DomainException("approval.named_accounts_required",
                $"This proposal needs {proposal.RequiredApprovals} approvals from named accounts; the shared console login cannot approve it. Configure Console:Operators.");
        proposal.Approve(who.Name, hash, clock.UtcNow);
        await store.SaveAsync(proposal, ct);
        return proposal;
    }

    internal static async Task<bool> ExpireIfIncidentResolvedAsync(Proposal proposal, IIncidentReader incidents, IProposalStore store, DateTime now,
        CancellationToken ct)
    {
        if (proposal.Status != ProposalStatus.Pending) return false;
        var incident = await incidents.GetAsync(proposal.IncidentId, ct);
        if (incident is { IsActive: true }) return false;
        proposal.Expire(now, true);
        await store.SaveAsync(proposal, ct);
        return true;
    }
}

public sealed class RejectProposal(IProposalReader reader, IProposalStore store, IIncidentReader incidents, IClock clock)
{
    public async Task<Proposal?> RunAsync(Guid id, string by, string hash, string reason, CancellationToken ct)
    {
        if (await reader.GetAsync(id, ct) is not { } proposal) return null;
        if (await ApproveProposal.ExpireIfIncidentResolvedAsync(proposal, incidents, store, clock.UtcNow, ct))
            throw new DomainException("proposal.incident_resolved", "The incident was resolved, so the proposal expired");
        proposal.Reject(by, hash, reason, clock.UtcNow);
        await store.SaveAsync(proposal, ct);
        return proposal;
    }
}

public sealed class ExpireProposals(IProposalReader reader, IProposalStore store, IIncidentReader incidents, IClock clock)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var expired = 0;
        foreach (var proposal in await reader.PendingAsync(ct))
        {
            var incident = await incidents.GetAsync(proposal.IncidentId, ct);
            if (!proposal.Expire(clock.UtcNow, incident is not { IsActive: true })) continue;
            try
            {
                await store.SaveAsync(proposal, ct);
                expired++;
            }
            catch (DomainException)
            {
            }
        }
        return expired;
    }
}

public sealed class SetKillSwitch(IExecutionGateStore store, IClock clock)
{
    public async Task RunAsync(bool executionEnabled, string by, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(by)) throw new DomainException("kill_switch.by", "Who changed the kill switch is required");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("kill_switch.reason", "A reason is required to change the kill switch");
        await store.SetExecutionEnabledAsync(executionEnabled, by.Trim(), reason.Trim(), clock.UtcNow, ct);
    }
}

public sealed class ApprovalQueries(IProposalReader proposals, IExecutionGate gate, IAuditReader audit)
{
    public const int MaxPageSize = 200;

    public Task<IReadOnlyList<Proposal>> ForIncidentAsync(Guid incidentId, CancellationToken ct) => proposals.ForIncidentAsync(incidentId, ct);

    public Task<KillSwitchState> KillSwitchAsync(CancellationToken ct) => gate.KillSwitchAsync(ct);

    public Task<IReadOnlyList<AuditEntry>> AuditAsync(int page, int pageSize, CancellationToken ct)
    {
        var size = Math.Clamp(pageSize, 1, MaxPageSize);
        return audit.ListAsync(Math.Max(page, 0) * size, size, ct);
    }
}
