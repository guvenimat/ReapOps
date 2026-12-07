using Dapper;
using Npgsql;
using ReapOps.Application.Capacity;
using ReapOps.Domain.Capacity;

namespace ReapOps.Infrastructure.Persistence;

public sealed class ExecutionRepository(NpgsqlDataSource db) : IExecutionReader, IExecutionStore
{
    public sealed record ExecutionRecord(Guid ProposalId, Guid IncidentId, string ProposalHash, string Kind, string? Target, string? OverrideRef,
        string Status, string? Message, DateTime? ExpiresAt, DateTime CreatedAt, DateTime UpdatedAt);
    public sealed record IdRecord(Guid Id);
    public sealed record ProposalIdRecord(Guid Id);
    public sealed record EventRecord(Guid IncidentId, string Kind, string Detail, DateTime At);

    const string Columns = "proposal_id, incident_id, proposal_hash, kind, target, override_ref, status, message, expires_at, created_at, updated_at";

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
        var row = await conn.QuerySingleOrDefaultAsync<ExecutionRecord>($"SELECT {Columns} FROM executions WHERE proposal_id = @Id", new IdRecord(proposalId));
        return row is null ? null : Restore(row);
    }

    public async Task<IReadOnlyList<Execution>> OpenAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ExecutionRecord>($"SELECT {Columns} FROM executions WHERE status IN ('created', 'applied') ORDER BY created_at"))
            .Select(Restore).ToList();
    }

    public async Task<IReadOnlyList<Execution>> ForIncidentAsync(Guid incidentId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ExecutionRecord>($"SELECT {Columns} FROM executions WHERE incident_id = @Id ORDER BY created_at", new IdRecord(incidentId)))
            .Select(Restore).ToList();
    }

    public async Task SaveAsync(Execution e, string actor, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var status = Lower(e.Status);
        await conn.ExecuteAsync($"""
            INSERT INTO executions ({Columns})
            VALUES (@ProposalId, @IncidentId, @ProposalHash, @Kind, @Target, @OverrideRef, @Status, @Message, @ExpiresAt, @CreatedAt, @UpdatedAt)
            ON CONFLICT (proposal_id) DO UPDATE SET target = EXCLUDED.target, override_ref = EXCLUDED.override_ref, status = EXCLUDED.status,
                message = EXCLUDED.message, expires_at = EXCLUDED.expires_at, updated_at = EXCLUDED.updated_at
            """, new ExecutionRecord(e.ProposalId, e.IncidentId, e.ProposalHash, e.Kind, e.Target, e.OverrideRef, status, e.Message, e.ExpiresAt,
                e.CreatedAt, e.UpdatedAt), tx);
        var detail = $"{e.Kind} {status}: {e.Message}";
        await conn.ExecuteAsync("INSERT INTO incident_events (incident_id, kind, detail, at) VALUES (@IncidentId, @Kind, @Detail, @At)",
            new EventRecord(e.IncidentId, $"execution_{status}", detail, e.UpdatedAt), tx);
        var details = new Dictionary<string, string> { ["kind"] = e.Kind, ["incident_id"] = e.IncidentId.ToString() };
        if (e.Target is not null) details["target"] = e.Target;
        if (e.OverrideRef is not null) details["override"] = e.OverrideRef;
        if (e.ExpiresAt is { } at) details["expires_at"] = at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        await AuditLog.AppendAsync(conn, tx, new AuditRecord(e.UpdatedAt, actor, $"execution.{status}", "proposal", e.ProposalId.ToString(),
            e.ProposalHash, e.Message, AuditLog.Details(details)));
        await tx.CommitAsync(ct);
    }

    static string Lower(ExecutionStatus s) => s.ToString().ToLowerInvariant();

    static Execution Restore(ExecutionRecord r) => new(r.ProposalId, r.IncidentId, r.ProposalHash, r.Kind, r.Target, r.OverrideRef,
        Enum.Parse<ExecutionStatus>(r.Status, true), r.Message, r.ExpiresAt is { } x ? DateTime.SpecifyKind(x, DateTimeKind.Utc) : null,
        DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc), DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc));
}
