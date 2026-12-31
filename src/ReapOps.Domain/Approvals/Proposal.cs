using System.Security.Cryptography;
using System.Text;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Common;

namespace ReapOps.Domain.Approvals;

public enum ProposalStatus { Pending, Approved, Rejected, Expired }

public sealed record Approval(string By, string Hash, DateTime At);

public sealed record ProposalCreated(Guid ProposalId, Guid IncidentId, string ActionId, string By, string Hash, DateTime OccurredAt) : IDomainEvent;
public sealed record ProposalApproved(Guid ProposalId, string By, string Hash, int Received, int Required, DateTime OccurredAt) : IDomainEvent;
public sealed record ProposalRejected(Guid ProposalId, string By, string Hash, string Reason, DateTime OccurredAt) : IDomainEvent;
public sealed record ProposalExpired(Guid ProposalId, string Hash, string Reason, DateTime OccurredAt) : IDomainEvent;

public sealed class ApprovalPolicy(IReadOnlyDictionary<Risk, int> approvals, IReadOnlyDictionary<string, TimeSpan> expiry, TimeSpan defaultExpiry)
{
    public static readonly ApprovalPolicy Default = new(new Dictionary<Risk, int>(),
        new Dictionary<string, TimeSpan> { ["code_fix"] = TimeSpan.FromHours(24) }, TimeSpan.FromMinutes(30));

    public int RequiredApprovals(Risk risk) => approvals.TryGetValue(risk, out var n) && n > 0 ? n : 1;

    public TimeSpan ExpiryFor(string actionId) => expiry.TryGetValue(actionId, out var t) && t > TimeSpan.Zero ? t : defaultExpiry;
}

public sealed class Proposal : AggregateRoot
{
    public const int MaxValueLength = 500;
    public static readonly IReadOnlyList<string> BindingParameters = ["commit_sha", "image_digest"];
    public const string Verifier = "reapops-verifier";
    public static readonly IReadOnlyList<string> SystemActors = [Verifier, "reapops-executor", "reapops-controller", "reapops"];

    public static bool IsSystemActor(string? name) => name is not null && SystemActors.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    Proposal(Guid id, Guid incidentId, Guid? diagnosisId, string actionId, IReadOnlyDictionary<string, string> parameters, Risk risk, string hash,
        int requiredApprovals, ProposalStatus status, string createdBy, DateTime createdAt, DateTime expiresAt, string? closedBy, string? closeReason,
        DateTime? closedAt, IReadOnlyList<Approval> approvals, int version)
    {
        Id = id;
        IncidentId = incidentId;
        DiagnosisId = diagnosisId;
        ActionId = actionId;
        Parameters = parameters;
        Risk = risk;
        Hash = hash;
        RequiredApprovals = requiredApprovals;
        Status = status;
        CreatedBy = createdBy;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
        ClosedBy = closedBy;
        CloseReason = closeReason;
        ClosedAt = closedAt;
        _approvals = [.. approvals];
        Version = version;
    }

    readonly List<Approval> _approvals;

    public Guid Id { get; }
    public Guid IncidentId { get; }
    public Guid? DiagnosisId { get; }
    public string ActionId { get; }
    public IReadOnlyDictionary<string, string> Parameters { get; }
    public Risk Risk { get; }
    public string Hash { get; }
    public int RequiredApprovals { get; }
    public ProposalStatus Status { get; private set; }
    public string CreatedBy { get; }
    public DateTime CreatedAt { get; }
    public DateTime ExpiresAt { get; }
    public string? ClosedBy { get; private set; }
    public string? CloseReason { get; private set; }
    public DateTime? ClosedAt { get; private set; }
    public IReadOnlyList<Approval> Approvals => _approvals;
    public int Version { get; }

    public static Proposal Create(Guid id, Guid incidentId, Guid? diagnosisId, string actionId, IReadOnlyDictionary<string, string> parameters,
        string createdBy, ApprovalPolicy policy, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(createdBy)) throw new DomainException("proposal.created_by", "Who created the proposal is required");
        var action = ActionCatalog.Find(actionId) ?? throw new DomainException("proposal.action", $"Unknown action '{actionId}'");
        if (action.Id == ActionCatalog.Observe) throw new DomainException("proposal.action", "'observe' is not an action that can be proposed");
        if (IsSystemActor(createdBy) && !(string.Equals(createdBy.Trim(), Verifier, StringComparison.OrdinalIgnoreCase) && action.Id == ActionCatalog.EndCapacityOverride))
            throw new DomainException("proposal.created_by", $"{createdBy.Trim()} may not propose {action.Id}");
        var clean = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
        {
            if (!action.Parameters.Contains(key) && !BindingParameters.Contains(key))
                throw new DomainException("proposal.parameters", $"'{key}' is not a parameter of {action.Id}");
            var v = value?.Trim() ?? "";
            if (v.Length == 0) throw new DomainException("proposal.parameters", $"'{key}' needs a value");
            if (v.Length > MaxValueLength) throw new DomainException("proposal.parameters", $"'{key}' is longer than {MaxValueLength} characters");
            clean[key] = v;
        }
        var missing = action.Parameters.Where(p => !clean.ContainsKey(p)).ToList();
        if (missing.Count > 0) throw new DomainException("proposal.parameters", $"{action.Id} needs {string.Join(", ", missing)}");
        var hash = ComputeHash(incidentId, action.Id, clean);
        var proposal = new Proposal(id, incidentId, diagnosisId, action.Id, clean, action.Risk, hash, policy.RequiredApprovals(action.Risk),
            ProposalStatus.Pending, createdBy.Trim(), now, now + policy.ExpiryFor(action.Id), null, null, null, [], 0);
        proposal.Raise(new ProposalCreated(id, incidentId, action.Id, proposal.CreatedBy, hash, now));
        return proposal;
    }

    public static Proposal Restore(Guid id, Guid incidentId, Guid? diagnosisId, string actionId, IReadOnlyDictionary<string, string> parameters, Risk risk,
        string hash, int requiredApprovals, ProposalStatus status, string createdBy, DateTime createdAt, DateTime expiresAt, string? closedBy,
        string? closeReason, DateTime? closedAt, IReadOnlyList<Approval> approvals, int version) =>
        new(id, incidentId, diagnosisId, actionId, parameters, risk, hash, requiredApprovals, status, createdBy, createdAt, expiresAt, closedBy,
            closeReason, closedAt, approvals, version);

    public static string ComputeHash(Guid incidentId, string actionId, IReadOnlyDictionary<string, string> parameters)
    {
        var sb = new StringBuilder("reapops.proposal.v1");
        Field(sb, incidentId.ToString("D"));
        Field(sb, actionId);
        var sorted = parameters.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        Field(sb, sorted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (key, value) in sorted)
        {
            Field(sb, key);
            Field(sb, value);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    static void Field(StringBuilder sb, string value) =>
        sb.Append('|').Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value);

    public void Approve(string by, string presentedHash, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(by)) throw new DomainException("proposal.approved_by", "Who approved the proposal is required");
        var name = by.Trim();
        if (IsSystemActor(name)) throw new DomainException("proposal.approved_by", $"{name} is a system account and cannot approve");
        EnsureOpen(presentedHash, now);
        if (_approvals.Any(a => string.Equals(a.By, name, StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("proposal.already_approved", $"{name} has already approved this proposal");
        _approvals.Add(new Approval(name, Hash, now));
        if (_approvals.Count >= RequiredApprovals)
        {
            Status = ProposalStatus.Approved;
            Close(name, "approved", now);
        }
        Raise(new ProposalApproved(Id, name, Hash, _approvals.Count, RequiredApprovals, now));
    }

    public void Reject(string by, string presentedHash, string reason, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(by)) throw new DomainException("proposal.rejected_by", "Who rejected the proposal is required");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("proposal.reason", "A reason is required to reject a proposal");
        if (IsSystemActor(by)) throw new DomainException("proposal.rejected_by", $"{by.Trim()} is a system account and cannot reject");
        EnsureOpen(presentedHash, now);
        Status = ProposalStatus.Rejected;
        Close(by.Trim(), reason.Trim(), now);
        Raise(new ProposalRejected(Id, by.Trim(), Hash, reason.Trim(), now));
    }

    public bool Expire(DateTime now, bool incidentResolved)
    {
        if (Status != ProposalStatus.Pending) return false;
        string reason;
        if (incidentResolved) reason = "the incident was resolved";
        else if (now >= ExpiresAt) reason = "no decision before the approval window ended";
        else return false;
        Status = ProposalStatus.Expired;
        Close(null, reason, now);
        Raise(new ProposalExpired(Id, Hash, reason, now));
        return true;
    }

    void EnsureOpen(string presentedHash, DateTime now)
    {
        if (Status != ProposalStatus.Pending)
            throw new DomainException("proposal.closed", $"The proposal is already {Status.ToString().ToLowerInvariant()}");
        if (now >= ExpiresAt) throw new DomainException("proposal.expired", "The proposal has expired");
        if (!string.Equals(presentedHash?.Trim(), Hash, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("proposal.hash", "The proposal changed since it was shown; reload it before deciding");
    }

    void Close(string? by, string reason, DateTime now)
    {
        ClosedBy = by;
        CloseReason = reason;
        ClosedAt = now;
    }
}
