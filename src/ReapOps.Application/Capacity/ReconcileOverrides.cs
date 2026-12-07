using System.Globalization;
using ReapOps.Application.Approvals;
using ReapOps.Application.Ports;
using ReapOps.Domain.Capacity;

namespace ReapOps.Application.Capacity;

public interface ICapacityReader
{
    Task<IReadOnlyList<CapacityOverride>> OverridesAsync(string @namespace, CancellationToken ct);
    Task<HpaState?> HpaAsync(string @namespace, string name, CancellationToken ct);
    Task<CapacityOverride?> OverrideAsync(string @namespace, string name, CancellationToken ct);
}

public interface ICapacityWriter
{
    Task ApplyAsync(HpaState hpa, int maxReplicas, string overrideRef, CancellationToken ct);
    Task RestoreAsync(HpaState hpa, int originalMaxReplicas, CancellationToken ct);
    Task SetStatusAsync(CapacityOverride o, OverrideStatus status, CancellationToken ct);
    Task SetFinalizerAsync(CapacityOverride o, bool present, CancellationToken ct);
}

public interface IAuditWriter
{
    Task AppendAsync(string actor, string action, string targetType, string targetId, string? proposalHash, string? reason,
        IReadOnlyDictionary<string, string> details, DateTime at, CancellationToken ct);
}

public sealed class CapacityOptions
{
    public Dictionary<string, int> HardCaps { get; set; } = [];
    public TimeSpan MaxTtl { get; set; } = TimeSpan.FromHours(24);
    public int IntervalSeconds { get; set; } = 15;
    public List<string> Namespaces { get; set; } = [];

    public CapacityLimits Limits() => new(HardCaps.ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal), MaxTtl > TimeSpan.Zero ? MaxTtl : TimeSpan.FromHours(24));
}

public sealed record ReconcileResult(int Overrides, int Applied, int Restored, int Rejected, int Held, int Failed, IReadOnlyList<string> Errors);

public sealed class ReconcileOverrides(ICapacityReader reader, ICapacityWriter writer, IExecutionGate gate, IAuditWriter audit, IClock clock,
    CapacityOptions options)
{
    public const string Actor = "reapops-controller";

    sealed class Counts
    {
        public int Overrides, Applied, Restored, Rejected, Held, Failed;
        public List<string> Errors { get; } = [];
        public ReconcileResult Result() => new(Overrides, Applied, Restored, Rejected, Held, Failed, Errors);
    }

    public async Task<ReconcileResult> RunAsync(CancellationToken ct) => await RunAsync(sweepOnly: false, ct);

    public async Task<ReconcileResult> SweepAsync(CancellationToken ct) => await RunAsync(sweepOnly: true, ct);

    async Task<ReconcileResult> RunAsync(bool sweepOnly, CancellationToken ct)
    {
        var counts = new Counts();
        var limits = options.Limits();
        bool? executionEnabled = null;
        foreach (var ns in options.Namespaces.Distinct(StringComparer.Ordinal))
        {
            IReadOnlyList<CapacityOverride> overrides;
            try
            {
                overrides = await reader.OverridesAsync(ns, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                counts.Errors.Add($"{ns}: {ex.Message}");
                continue;
            }
            foreach (var o in overrides)
            {
                counts.Overrides++;
                try
                {
                    if (sweepOnly)
                    {
                        if (o.Phase == OverridePhase.Applied && o.IsExpired(clock.UtcNow)) await ExpireAsync(o, counts, "sweeper", ct);
                        continue;
                    }
                    executionEnabled ??= await gate.IsExecutionEnabledAsync(ct);
                    await ReconcileAsync(o, overrides, limits, executionEnabled.Value, counts, ct);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
                {
                    counts.Errors.Add($"{o.Ref}: {ex.Message}");
                }
            }
        }
        if (sweepOnly && counts.Errors.Count > 0)
            await audit.AppendAsync(Actor, "capacity.sweep_failed", "capacity_override", "*", null, string.Join("; ", counts.Errors),
                new Dictionary<string, string> { ["via"] = "sweeper" }, clock.UtcNow, ct);
        return counts.Result();
    }

    async Task ReconcileAsync(CapacityOverride o, IReadOnlyList<CapacityOverride> all, CapacityLimits limits, bool executionEnabled, Counts counts,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (o.Deleting)
        {
            if (o.Phase == OverridePhase.Applied) await ExpireAsync(o, counts, "deleted", ct);
            if (o.HasFinalizer) await writer.SetFinalizerAsync(o, false, ct);
            return;
        }
        if (o.IsTerminal)
        {
            if (o.HasFinalizer) await writer.SetFinalizerAsync(o, false, ct);
            return;
        }
        if (o.Phase == OverridePhase.Applied)
        {
            if (o.IsExpired(now))
            {
                await ExpireAsync(o, counts, "expired", ct);
                if (o.HasFinalizer) await writer.SetFinalizerAsync(o, false, ct);
                return;
            }
            var current = await reader.HpaAsync(o.Namespace, o.Spec.Target, ct);
            if (!CapacityRules.IsAppliedBy(o, current) || current!.MaxReplicas != o.Spec.MaxReplicas)
                await FailAsync(o, current, counts, ct);
            return;
        }
        if (o.IsExpired(now))
        {
            await SetAsync(o, "capacity.expired", "expired before it could be applied",
                new OverrideStatus(OverridePhase.Expired, Message: "expired before it could be applied"), null, ct);
            return;
        }
        if (!o.HasFinalizer) await writer.SetFinalizerAsync(o, true, ct);
        var hpa = await reader.HpaAsync(o.Namespace, o.Spec.Target, ct);
        if (hpa is not null && CapacityRules.IsAppliedBy(o, hpa) && hpa.MaxReplicas == o.Spec.MaxReplicas)
        {
            await MarkAppliedAsync(o, hpa.OriginalMaxAnnotation ?? hpa.MaxReplicas, counts, ct);
            return;
        }
        var otherActive = all.Any(x => x.Name != o.Name && x.Spec.Target == o.Spec.Target && x.Phase == OverridePhase.Applied && !x.Deleting);
        if (limits.Rejection(o, hpa, otherActive, now) is { } reason)
        {
            counts.Rejected++;
            await SetAsync(o, "capacity.rejected", reason, new OverrideStatus(OverridePhase.Rejected, Message: reason), null, ct);
            return;
        }
        if (!executionEnabled)
        {
            if (o.Phase == OverridePhase.Held) return;
            counts.Held++;
            const string held = "execution is disabled by the kill switch";
            await SetAsync(o, "capacity.held", held, new OverrideStatus(OverridePhase.Held, Message: held), null, ct);
            return;
        }
        await writer.ApplyAsync(hpa!, o.Spec.MaxReplicas, o.Ref, ct);
        await MarkAppliedAsync(o, hpa!.MaxReplicas, counts, ct);
    }

    async Task MarkAppliedAsync(CapacityOverride o, int original, Counts counts, CancellationToken ct)
    {
        counts.Applied++;
        var status = new OverrideStatus(OverridePhase.Applied, original, clock.UtcNow, null,
            $"maxReplicas raised from {original.ToString(CultureInfo.InvariantCulture)} to {o.Spec.MaxReplicas.ToString(CultureInfo.InvariantCulture)}");
        await SetAsync(o, "capacity.applied", o.Spec.Reason, status, new Dictionary<string, string>
        {
            ["from"] = original.ToString(CultureInfo.InvariantCulture),
            ["to"] = o.Spec.MaxReplicas.ToString(CultureInfo.InvariantCulture),
        }, ct);
    }

    async Task ExpireAsync(CapacityOverride o, Counts counts, string why, CancellationToken ct)
    {
        var hpa = await reader.HpaAsync(o.Namespace, o.Spec.Target, ct);
        switch (CapacityRules.Restore(o, hpa))
        {
            case RestoreOutcome.Restore:
                var original = o.Status?.OriginalMaxReplicas ?? hpa!.OriginalMaxAnnotation
                    ?? throw new InvalidOperationException($"{o.Ref}: the original maxReplicas is unknown");
                await writer.RestoreAsync(hpa!, original, ct);
                counts.Restored++;
                await SetAsync(o, "capacity.restored", why,
                    (o.Status ?? new OverrideStatus(OverridePhase.Applied)) with
                    {
                        Phase = OverridePhase.Expired,
                        RestoredAt = clock.UtcNow,
                        Message = $"maxReplicas restored to {original.ToString(CultureInfo.InvariantCulture)} ({why})",
                    },
                    new Dictionary<string, string> { ["to"] = original.ToString(CultureInfo.InvariantCulture), ["via"] = why }, ct);
                break;
            case RestoreOutcome.AlreadyRestored:
                await writer.SetStatusAsync(o, (o.Status ?? new OverrideStatus(OverridePhase.Applied)) with
                {
                    Phase = OverridePhase.Expired,
                    RestoredAt = o.Status?.RestoredAt ?? clock.UtcNow,
                    Message = "already restored",
                }, ct);
                break;
            default:
                await FailAsync(o, hpa, counts, ct);
                break;
        }
    }

    async Task FailAsync(CapacityOverride o, HpaState? hpa, Counts counts, CancellationToken ct)
    {
        counts.Failed++;
        var message = hpa is null
            ? $"the autoscaler {o.HpaKey} disappeared; nothing restored"
            : $"the autoscaler {o.HpaKey} was changed by someone else (maxReplicas {hpa.MaxReplicas.ToString(CultureInfo.InvariantCulture)}, override {hpa.OverrideAnnotation ?? "none"}); nothing restored, annotations left for a human";
        await SetAsync(o, "capacity.failed", message, (o.Status ?? new OverrideStatus(OverridePhase.Applied)) with
        {
            Phase = OverridePhase.Failed,
            Message = message,
        }, null, ct);
    }

    async Task SetAsync(CapacityOverride o, string action, string? reason, OverrideStatus status, Dictionary<string, string>? details,
        CancellationToken ct)
    {
        await writer.SetStatusAsync(o, status, ct);
        var d = details ?? [];
        d["target"] = o.HpaKey;
        d["max_replicas"] = o.Spec.MaxReplicas.ToString(CultureInfo.InvariantCulture);
        if (o.Spec.ProposalId is { } pid) d["proposal_id"] = pid;
        if (o.Spec.ApprovedBy.Count > 0) d["approved_by"] = string.Join(", ", o.Spec.ApprovedBy);
        await audit.AppendAsync(Actor, action, "capacity_override", o.Ref, o.Spec.ProposalHash, reason, d, clock.UtcNow, ct);
    }
}
