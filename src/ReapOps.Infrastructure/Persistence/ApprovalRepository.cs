using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;
using ReapOps.Application.Approvals;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Common;

namespace ReapOps.Infrastructure.Persistence;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class ApprovalJsonContext : JsonSerializerContext;

public sealed record AuditRecord(DateTime At, string Actor, string Action, string TargetType, string TargetId, string? ProposalHash, string? Reason,
    string Details);

public static class AuditLog
{
    public const string System = "reapops";

    public static Task AppendAsync(NpgsqlConnection conn, NpgsqlTransaction tx, AuditRecord record) =>
        conn.ExecuteAsync("""
            INSERT INTO audit_log (at, actor, action, target_type, target_id, proposal_hash, reason, details)
            VALUES (@At, @Actor, @Action, @TargetType, @TargetId, @ProposalHash, @Reason, @Details::jsonb)
            """, record, tx);

    public static string Details(Dictionary<string, string> details) => JsonSerializer.Serialize(details, ApprovalJsonContext.Default.DictionaryStringString);

    public static Dictionary<string, string> ParseDetails(string json) =>
        JsonSerializer.Deserialize(json, ApprovalJsonContext.Default.DictionaryStringString) ?? [];
}

public sealed class ProposalRepository(NpgsqlDataSource db) : IProposalReader, IProposalStore
{
    public sealed record ProposalRecord(Guid Id, Guid IncidentId, Guid? DiagnosisId, string ActionId, string Parameters, string Risk, string Hash,
        int RequiredApprovals, string Status, string CreatedBy, DateTime CreatedAt, DateTime ExpiresAt, string? ClosedBy, string? CloseReason,
        DateTime? ClosedAt, int Version);
    public sealed record ApprovalRecord(Guid ProposalId, string ApprovedBy, string ProposalHash, DateTime At);
    public sealed record IdRecord(Guid Id);

    const string Columns = """
        p.id, p.incident_id, p.diagnosis_id, p.action_id, p.parameters::text AS parameters, p.risk, p.hash, p.required_approvals, p.status,
        p.created_by, p.created_at, p.expires_at, p.closed_by, p.close_reason, p.closed_at, p.version
        """;

    public async Task<Proposal?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<ProposalRecord>($"SELECT {Columns} FROM proposals p WHERE p.id = @Id", new IdRecord(id));
        var approvals = await conn.QueryAsync<ApprovalRecord>(
            "SELECT proposal_id, approved_by, proposal_hash, at FROM approvals WHERE proposal_id = @Id ORDER BY at", new IdRecord(id));
        return Restore(rows, approvals).SingleOrDefault();
    }

    public async Task<IReadOnlyList<Proposal>> ForIncidentAsync(Guid incidentId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<ProposalRecord>(
            $"SELECT {Columns} FROM proposals p WHERE p.incident_id = @Id ORDER BY p.created_at DESC", new IdRecord(incidentId));
        var approvals = await conn.QueryAsync<ApprovalRecord>("""
            SELECT a.proposal_id, a.approved_by, a.proposal_hash, a.at FROM approvals a JOIN proposals p ON p.id = a.proposal_id
            WHERE p.incident_id = @Id ORDER BY a.at
            """, new IdRecord(incidentId));
        return Restore(rows, approvals);
    }

    public async Task<IReadOnlyList<Proposal>> PendingAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<ProposalRecord>($"SELECT {Columns} FROM proposals p WHERE p.status = 'pending' ORDER BY p.expires_at");
        var approvals = await conn.QueryAsync<ApprovalRecord>("""
            SELECT a.proposal_id, a.approved_by, a.proposal_hash, a.at FROM approvals a JOIN proposals p ON p.id = a.proposal_id
            WHERE p.status = 'pending' ORDER BY a.at
            """);
        return Restore(rows, approvals);
    }

    public async Task SaveAsync(Proposal p, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var record = new ProposalRecord(p.Id, p.IncidentId, p.DiagnosisId, p.ActionId,
            JsonSerializer.Serialize(new Dictionary<string, string>(p.Parameters, StringComparer.Ordinal), ApprovalJsonContext.Default.DictionaryStringString),
            Lower(p.Risk), p.Hash, p.RequiredApprovals, Lower(p.Status), p.CreatedBy, p.CreatedAt, p.ExpiresAt, p.ClosedBy, p.CloseReason, p.ClosedAt,
            p.Version);
        if (p.DomainEvents.OfType<ProposalCreated>().Any())
        {
            await conn.ExecuteAsync("""
                INSERT INTO proposals (id, incident_id, diagnosis_id, action_id, parameters, risk, hash, required_approvals, status, created_by,
                    created_at, expires_at, closed_by, close_reason, closed_at, version)
                VALUES (@Id, @IncidentId, @DiagnosisId, @ActionId, @Parameters::jsonb, @Risk, @Hash, @RequiredApprovals, @Status, @CreatedBy,
                    @CreatedAt, @ExpiresAt, @ClosedBy, @CloseReason, @ClosedAt, 0)
                """, record, tx);
        }
        else
        {
            var changed = await conn.ExecuteAsync("""
                UPDATE proposals SET status = @Status, closed_by = @ClosedBy, close_reason = @CloseReason, closed_at = @ClosedAt, version = version + 1
                WHERE id = @Id AND version = @Version
                """, record, tx);
            if (changed == 0) throw new DomainException("proposal.conflict", "The proposal was changed by someone else; reload it and try again");
        }
        foreach (var a in p.Approvals)
            await conn.ExecuteAsync("""
                INSERT INTO approvals (proposal_id, approved_by, proposal_hash, at) VALUES (@ProposalId, @ApprovedBy, @ProposalHash, @At)
                ON CONFLICT DO NOTHING
                """, new ApprovalRecord(p.Id, a.By, a.Hash, a.At), tx);
        foreach (var e in p.DomainEvents)
            await AuditLog.AppendAsync(conn, tx, Describe(p, e));
        await tx.CommitAsync(ct);
    }

    public static AuditRecord Describe(Proposal p, IDomainEvent e)
    {
        var id = p.Id.ToString();
        return e switch
        {
            ProposalCreated c => new AuditRecord(c.OccurredAt, c.By, "proposal.created", "proposal", id, c.Hash, null, AuditLog.Details(new()
            {
                ["incident_id"] = c.IncidentId.ToString(),
                ["action_id"] = c.ActionId,
                ["risk"] = Lower(p.Risk),
                ["required_approvals"] = p.RequiredApprovals.ToString(CultureInfo.InvariantCulture),
                ["parameters"] = string.Join(", ", p.Parameters.Select(kv => $"{kv.Key}={kv.Value}")),
            })),
            ProposalApproved a => new AuditRecord(a.OccurredAt, a.By, "proposal.approved", "proposal", id, a.Hash, null, AuditLog.Details(new()
            {
                ["received"] = a.Received.ToString(CultureInfo.InvariantCulture),
                ["required"] = a.Required.ToString(CultureInfo.InvariantCulture),
                ["status"] = Lower(p.Status),
            })),
            ProposalRejected r => new AuditRecord(r.OccurredAt, r.By, "proposal.rejected", "proposal", id, r.Hash, r.Reason, AuditLog.Details([])),
            ProposalExpired x => new AuditRecord(x.OccurredAt, AuditLog.System, "proposal.expired", "proposal", id, x.Hash, x.Reason, AuditLog.Details([])),
            _ => new AuditRecord(e.OccurredAt, AuditLog.System, "proposal.event", "proposal", id, p.Hash, e.GetType().Name, AuditLog.Details([])),
        };
    }

    static List<Proposal> Restore(IEnumerable<ProposalRecord> rows, IEnumerable<ApprovalRecord> approvals)
    {
        var byProposal = approvals.ToLookup(a => a.ProposalId);
        return rows.Select(r => Proposal.Restore(r.Id, r.IncidentId, r.DiagnosisId, r.ActionId,
            new SortedDictionary<string, string>(AuditLog.ParseDetails(r.Parameters), StringComparer.Ordinal),
            Enum.Parse<Risk>(r.Risk, true), r.Hash, r.RequiredApprovals, Enum.Parse<ProposalStatus>(r.Status, true), r.CreatedBy, r.CreatedAt,
            r.ExpiresAt, r.ClosedBy, r.CloseReason, r.ClosedAt, byProposal[r.Id].Select(a => new Approval(a.ApprovedBy, a.ProposalHash, a.At)).ToList(),
            r.Version)).ToList();
    }

    static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}

public sealed class SettingsRepository(NpgsqlDataSource db) : IExecutionGate, IExecutionGateStore, IAuditReader
{
    public const string ExecutionEnabledKey = "execution_enabled";

    public sealed record KeyRecord(string Key);
    public sealed record SettingRecord(string Key, string Value, string? UpdatedBy, DateTime? UpdatedAt, string? Reason);
    public sealed record PageRecord(int Offset, int Limit);
    public sealed record AuditRow(long Id, DateTime At, string Actor, string Action, string TargetType, string TargetId, string? ProposalHash,
        string? Reason, string Details);

    public async Task<bool> IsExecutionEnabledAsync(CancellationToken ct) => (await KillSwitchAsync(ct)).ExecutionEnabled;

    public async Task<KillSwitchState> KillSwitchAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<SettingRecord>(
            "SELECT key, value, updated_by, updated_at, reason FROM settings WHERE key = @Key", new KeyRecord(ExecutionEnabledKey));
        return row is null ? new KillSwitchState(true, null, null, null) : new KillSwitchState(row.Value != "false", row.UpdatedBy, row.UpdatedAt, row.Reason);
    }

    public async Task SetExecutionEnabledAsync(bool enabled, string by, string reason, DateTime at, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var current = await conn.QuerySingleOrDefaultAsync<SettingRecord>(
            "SELECT key, value, updated_by, updated_at, reason FROM settings WHERE key = @Key FOR UPDATE", new KeyRecord(ExecutionEnabledKey), tx);
        var was = current is null || current.Value != "false";
        if (was == enabled && current is not null)
        {
            await tx.CommitAsync(ct);
            return;
        }
        var value = enabled ? "true" : "false";
        await conn.ExecuteAsync("""
            INSERT INTO settings (key, value, updated_by, updated_at, reason) VALUES (@Key, @Value, @UpdatedBy, @UpdatedAt, @Reason)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_by = excluded.updated_by, updated_at = excluded.updated_at,
                reason = excluded.reason
            """, new SettingRecord(ExecutionEnabledKey, value, by, at, reason), tx);
        await AuditLog.AppendAsync(conn, tx, KillSwitchAudit(was, enabled, by, reason, at));
        await tx.CommitAsync(ct);
    }

    public static AuditRecord KillSwitchAudit(bool was, bool enabled, string by, string reason, DateTime at) =>
        new(at, by, enabled ? "kill_switch.released" : "kill_switch.engaged", "setting", ExecutionEnabledKey, null, reason, AuditLog.Details(new()
        {
            ["from"] = was ? "true" : "false",
            ["to"] = enabled ? "true" : "false",
        }));

    public async Task<IReadOnlyList<AuditEntry>> ListAsync(int offset, int limit, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<AuditRow>("""
            SELECT id, at, actor, action, target_type, target_id, proposal_hash, reason, details::text AS details FROM audit_log
            ORDER BY at DESC, id DESC OFFSET @Offset LIMIT @Limit
            """, new PageRecord(offset, limit));
        return rows.Select(r => new AuditEntry(r.Id, r.At, r.Actor, r.Action, r.TargetType, r.TargetId, r.ProposalHash, r.Reason,
            AuditLog.ParseDetails(r.Details))).ToList();
    }
}

public sealed class AuditWriter(NpgsqlDataSource db) : ReapOps.Application.Capacity.IAuditWriter
{
    public async Task AppendAsync(string actor, string action, string targetType, string targetId, string? proposalHash, string? reason,
        IReadOnlyDictionary<string, string> details, DateTime at, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await AuditLog.AppendAsync(conn, tx, new AuditRecord(at, actor, action, targetType, targetId, proposalHash, reason,
            AuditLog.Details(new Dictionary<string, string>(details, StringComparer.Ordinal))));
        await tx.CommitAsync(ct);
    }
}
