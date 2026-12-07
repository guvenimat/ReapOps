using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;

namespace ReapOps.Application.Approvals;

public sealed record AuditEntry(long Id, DateTime At, string Actor, string Action, string TargetType, string TargetId, string? ProposalHash,
    string? Reason, IReadOnlyDictionary<string, string> Details);

public sealed record KillSwitchState(bool ExecutionEnabled, string? ChangedBy, DateTime? ChangedAt, string? Reason);

public sealed record Approver(string Name, bool NamedAccount);

public interface IProposalReader
{
    Task<Proposal?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Proposal>> ForIncidentAsync(Guid incidentId, CancellationToken ct);
    Task<IReadOnlyList<Proposal>> PendingAsync(CancellationToken ct);
}

public interface IProposalStore
{
    Task SaveAsync(Proposal proposal, CancellationToken ct);
}

public interface IExecutionGate
{
    Task<bool> IsExecutionEnabledAsync(CancellationToken ct);
    Task<KillSwitchState> KillSwitchAsync(CancellationToken ct);
}

public interface IExecutionGateStore
{
    Task SetExecutionEnabledAsync(bool enabled, string by, string reason, DateTime at, CancellationToken ct);
}

public interface IAuditReader
{
    Task<IReadOnlyList<AuditEntry>> ListAsync(int offset, int limit, CancellationToken ct);
}

public sealed class ApprovalOptions
{
    public Dictionary<string, int> Approvals { get; set; } = [];
    public int DefaultExpiryMinutes { get; set; } = 30;
    public Dictionary<string, int> ExpiryMinutes { get; set; } = new(StringComparer.Ordinal) { ["code_fix"] = 1440 };
    public string ConsoleUrl { get; set; } = "http://localhost:8090";

    public ApprovalPolicy Policy()
    {
        var approvals = new Dictionary<Risk, int>();
        foreach (var (key, value) in Approvals)
            if (Enum.TryParse<Risk>(key, true, out var risk)) approvals[risk] = value;
        return new ApprovalPolicy(approvals, ExpiryMinutes.ToDictionary(e => e.Key, e => TimeSpan.FromMinutes(e.Value), StringComparer.Ordinal),
            TimeSpan.FromMinutes(DefaultExpiryMinutes > 0 ? DefaultExpiryMinutes : 30));
    }
}
