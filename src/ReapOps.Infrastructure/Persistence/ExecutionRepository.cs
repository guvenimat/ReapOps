using Dapper;
using Npgsql;
using ReapOps.Application.Capacity;
using ReapOps.Domain.Capacity;

namespace ReapOps.Infrastructure.Persistence;

public sealed class ExecutionRepository(NpgsqlDataSource db) : IExecutionReader, IExecutionStore
{
    public sealed record ExecutionRecord(Guid ProposalId, Guid IncidentId, string ProposalHash, string Kind, string? Target, string? OverrideRef,
        string Status, string? Message, DateTime? ExpiresAt, DateTime CreatedAt, DateTime UpdatedAt, string? VerificationStatus = null,
        DateTime? VerificationStartedAt = null, DateTime? VerificationEndsAt = null, string? VerificationDetail = null, DateTime? VerificationDecidedAt = null,
        Guid? FollowUpProposalId = null, string? PullRequestUrl = null);
    public sealed record VerificationRecord(Guid ProposalId, string Status, DateTime StartedAt, DateTime EndsAt, string? Detail, DateTime? DecidedAt,
        Guid? FollowUpProposalId);
    public sealed record IdRecord(Guid Id);
    public sealed record ProposalIdRecord(Guid Id);
    public sealed record EventRecord(Guid IncidentId, string Kind, string Detail, DateTime At);

    const string Columns = "proposal_id, incident_id, proposal_hash, kind, target, override_ref, status, message, expires_at, created_at, updated_at, pull_request_url";
    const string AllColumns = $"""
        {Columns}, verification_status, verification_started_at, verification_ends_at, verification_detail, verification_decided_at, follow_up_proposal_id
        """;

    public async Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ProposalIdRecord>("""
            SELECT p.id FROM proposals p LEFT JOIN executions e ON e.proposal_id = p.id
            WHERE p.status = 'approved' AND (e.proposal_id IS NULL OR e.status = 'held')
            ORDER BY p.closed_at
            """)).Select(r => r.Id).ToList();
    }

    public async Task<Execution?> GetAsync(Guid proposalId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<ExecutionRecord>($"SELECT {AllColumns} FROM executions WHERE proposal_id = @Id", new IdRecord(proposalId));
        return row is null ? null : Restore(row);
    }

    public async Task<IReadOnlyList<Execution>> OpenAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ExecutionRecord>($"SELECT {AllColumns} FROM executions WHERE status IN ('created', 'applied') ORDER BY created_at"))
            .Select(Restore).ToList();
    }

    public async Task<IReadOnlyList<Execution>> ToVerifyAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ExecutionRecord>($"""
            SELECT {AllColumns} FROM executions
            WHERE verification_status = 'verifying' OR (status = 'applied' AND verification_status IS NULL)
            ORDER BY created_at
            """)).Select(Restore).ToList();
    }

    public async Task<IReadOnlyList<Execution>> ForIncidentAsync(Guid incidentId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ExecutionRecord>($"SELECT {AllColumns} FROM executions WHERE incident_id = @Id ORDER BY created_at", new IdRecord(incidentId)))
            .Select(Restore).ToList();
    }

    public async Task SaveAsync(Execution e, string actor, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var status = Lower(e.Status);
        await conn.ExecuteAsync($"""
            INSERT INTO executions ({Columns})
            VALUES (@ProposalId, @IncidentId, @ProposalHash, @Kind, @Target, @OverrideRef, @Status, @Message, @ExpiresAt, @CreatedAt, @UpdatedAt, @PullRequestUrl)
            ON CONFLICT (proposal_id) DO UPDATE SET target = EXCLUDED.target, override_ref = EXCLUDED.override_ref, status = EXCLUDED.status,
                message = EXCLUDED.message, expires_at = EXCLUDED.expires_at, updated_at = EXCLUDED.updated_at,
                pull_request_url = EXCLUDED.pull_request_url
            """, new ExecutionRecord(e.ProposalId, e.IncidentId, e.ProposalHash, e.Kind, e.Target, e.OverrideRef, status, e.Message, e.ExpiresAt,
                e.CreatedAt, e.UpdatedAt, PullRequestUrl: e.PullRequestUrl), tx);
        var detail = $"{e.Kind} {status}: {e.Message}";
        await conn.ExecuteAsync("INSERT INTO incident_events (incident_id, kind, detail, at) VALUES (@IncidentId, @Kind, @Detail, @At)",
            new EventRecord(e.IncidentId, $"execution_{status}", detail, e.UpdatedAt), tx);
        var details = new Dictionary<string, string> { ["kind"] = e.Kind, ["incident_id"] = e.IncidentId.ToString() };
        if (e.Target is not null) details["target"] = e.Target;
        if (e.OverrideRef is not null) details["override"] = e.OverrideRef;
        if (e.PullRequestUrl is not null) details["pull_request"] = e.PullRequestUrl;
        if (e.ExpiresAt is { } at) details["expires_at"] = at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        await AuditLog.AppendAsync(conn, tx, new AuditRecord(e.UpdatedAt, actor, $"execution.{status}", "proposal", e.ProposalId.ToString(),
            e.ProposalHash, e.Message, AuditLog.Details(details)));
        await tx.CommitAsync(ct);
    }

    public async Task<bool> SaveVerificationAsync(Execution e, DateTime at, string actor, CancellationToken ct)
    {
        var v = e.Verification ?? throw new ArgumentException("The execution has no verification", nameof(e));
        var status = ExecutionVerification.Name(v.Status);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var changed = await conn.ExecuteAsync("""
            UPDATE executions SET verification_status = @Status, verification_started_at = @StartedAt, verification_ends_at = @EndsAt,
                verification_detail = @Detail, verification_decided_at = @DecidedAt, follow_up_proposal_id = @FollowUpProposalId
            WHERE proposal_id = @ProposalId
              AND (verification_status IS NULL OR (verification_status = 'verifying' AND @Status <> 'verifying'))
            """, new VerificationRecord(e.ProposalId, status, v.StartedAt, v.EndsAt, v.Detail, v.DecidedAt, v.FollowUpProposalId), tx);
        if (changed == 0) return false;
        await conn.ExecuteAsync("INSERT INTO incident_events (incident_id, kind, detail, at) VALUES (@IncidentId, @Kind, @Detail, @At)",
            new EventRecord(e.IncidentId, $"verification_{status}", $"{e.Kind} {status.Replace('_', ' ')}: {v.Detail}", at), tx);
        var details = new Dictionary<string, string>
        {
            ["kind"] = e.Kind,
            ["incident_id"] = e.IncidentId.ToString(),
            ["window_ends_at"] = v.EndsAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
        if (v.FollowUpProposalId is { } followUp) details["follow_up_proposal_id"] = followUp.ToString();
        await AuditLog.AppendAsync(conn, tx, new AuditRecord(at, actor, $"verification.{status}", "proposal", e.ProposalId.ToString(), e.ProposalHash,
            v.Detail, AuditLog.Details(details)));
        await tx.CommitAsync(ct);
        return true;
    }

    static string Lower(ExecutionStatus s) => s.ToString().ToLowerInvariant();

    static Execution Restore(ExecutionRecord r) => new(r.ProposalId, r.IncidentId, r.ProposalHash, r.Kind, r.Target, r.OverrideRef,
        Enum.Parse<ExecutionStatus>(r.Status, true), r.Message, Utc(r.ExpiresAt), Utc(r.CreatedAt), Utc(r.UpdatedAt))
    {
        PullRequestUrl = r.PullRequestUrl,
        Verification = r is { VerificationStatus: { } status, VerificationStartedAt: { } started, VerificationEndsAt: { } ends }
            ? new ExecutionVerification(ExecutionVerification.Parse(status), Utc(started), Utc(ends), r.VerificationDetail, Utc(r.VerificationDecidedAt),
                r.FollowUpProposalId)
            : null,
    };

    static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc);

    static DateTime? Utc(DateTime? at) => at is { } x ? Utc(x) : null;
}
