namespace ReapOps.Domain.Capacity;

public enum OverridePhase { Pending, Applied, Held, Expired, Rejected, Failed }

public sealed record OverrideSpec(string Target, int MaxReplicas, DateTime? ExpiresAt, string? ProposalId, string? ProposalHash,
    IReadOnlyList<string> ApprovedBy, string? Reason);

public sealed record OverrideStatus(OverridePhase Phase, int? OriginalMaxReplicas = null, DateTime? AppliedAt = null, DateTime? RestoredAt = null,
    string? Message = null);

public sealed record CapacityOverride(string Namespace, string Name, OverrideSpec Spec, OverrideStatus? Status, bool Deleting, IReadOnlyList<string> Finalizers)
{
    public const string Finalizer = "ops.reapops.dev/restore";

    public OverridePhase Phase => Status?.Phase ?? OverridePhase.Pending;

    public string Ref => $"{Namespace}/{Name}";

    public string HpaKey => $"{Namespace}/{Spec.Target}";

    public bool HasFinalizer => Finalizers.Contains(Finalizer);

    public bool IsTerminal => Phase is OverridePhase.Expired or OverridePhase.Rejected or OverridePhase.Failed;

    public bool IsExpired(DateTime now) => Spec.ExpiresAt is { } at && now >= at;
}

public sealed record HpaState(string Namespace, string Name, int MaxReplicas, int? OriginalMaxAnnotation, string? OverrideAnnotation, string? ScaleTarget = null)
{
    public const string OriginalAnnotation = "ops.reapops.dev/original-max-replicas";
    public const string OverrideRefAnnotation = "ops.reapops.dev/override";
}

public sealed record RaiseTarget(string Namespace, string Hpa, int MaxReplicas, TimeSpan Duration)
{
    public string HpaKey => $"{Namespace}/{Hpa}";
}

public sealed class CapacityLimits(IReadOnlyDictionary<string, int> hardCaps, TimeSpan maxTtl)
{
    public TimeSpan MaxTtl => maxTtl;

    public (RaiseTarget? Target, string? Error) ResolveRaise(IReadOnlyDictionary<string, string> parameters, IReadOnlyCollection<string> namespaces)
    {
        var workload = parameters.GetValueOrDefault("workload")?.Trim() ?? "";
        if (workload.Length == 0) return (null, "workload is required");
        var matches = hardCaps.Keys
            .Select(k => (Key: k, Parts: k.Split('/')))
            .Where(k => k.Parts.Length == 2 && namespaces.Contains(k.Parts[0]) && (k.Parts[1] == workload || k.Key == workload))
            .ToList();
        if (matches.Count == 0)
            return (null, $"workload '{workload}' is not an autoscaler with a configured hard cap in the watched namespaces ({string.Join(", ", namespaces)})");
        if (matches.Count > 1)
            return (null, $"workload '{workload}' matches more than one autoscaler ({string.Join(", ", matches.Select(m => m.Key))}); use <namespace>/<name>");
        var (key, parts) = matches[0];
        var cap = HardCap(key)!.Value;
        if (!int.TryParse(parameters.GetValueOrDefault("max_replicas"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var max) || max < 1)
            return (null, "max_replicas must be a whole number of at least 1");
        if (max > cap) return (null, $"max_replicas {max} is above the hard cap {cap} for {key}");
        if (!double.TryParse(parameters.GetValueOrDefault("hours"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hours)
            || double.IsNaN(hours) || hours <= 0)
            return (null, "hours must be a number greater than 0");
        if (TimeSpan.FromHours(hours) > maxTtl) return (null, $"hours {hours} is more than the maximum of {maxTtl.TotalHours:0.#}");
        return (new RaiseTarget(parts[0], parts[1], max, TimeSpan.FromHours(hours)), null);
    }

    public int? HardCap(string hpaKey) => hardCaps.TryGetValue(hpaKey, out var cap) && cap > 0 ? cap : null;

    public string? Rejection(CapacityOverride o, HpaState? hpa, bool otherActive, DateTime now)
    {
        if (o.Spec.MaxReplicas < 1) return "maxReplicas must be at least 1";
        if (o.Spec.ExpiresAt is not { } expires) return "expiresAt is required";
        if (expires <= now) return "expiresAt is in the past";
        if (expires > now + maxTtl) return $"expiresAt is more than {maxTtl.TotalHours:0.#} h away; the maximum is {maxTtl.TotalHours:0.#} h";
        if (HardCap(o.HpaKey) is not { } cap) return $"no hard cap is configured for {o.HpaKey}; overrides are denied by default";
        if (o.Spec.MaxReplicas > cap) return $"maxReplicas {o.Spec.MaxReplicas} is above the hard cap {cap} for {o.HpaKey}";
        if (hpa is null) return $"the autoscaler {o.HpaKey} does not exist";
        if (otherActive || (hpa.OverrideAnnotation is { } owner && owner != o.Ref))
            return $"another override is already active on {o.HpaKey}";
        if (o.Spec.MaxReplicas <= hpa.MaxReplicas)
            return $"maxReplicas {o.Spec.MaxReplicas} does not raise the current ceiling {hpa.MaxReplicas}; an override never lowers it";
        return null;
    }
}

public enum RestoreOutcome { Restore, AlreadyRestored, ChangedByOthers }

public static class CapacityRules
{
    public static bool IsAppliedBy(CapacityOverride o, HpaState? hpa) => hpa?.OverrideAnnotation == o.Ref;

    public static bool IsStaleOwner(CapacityOverride o) => o.IsTerminal && o.Deleting;

    public static RestoreOutcome Restore(CapacityOverride o, HpaState? hpa)
    {
        if (hpa is null || !IsAppliedBy(o, hpa)) return RestoreOutcome.AlreadyRestored;
        return hpa.MaxReplicas == o.Spec.MaxReplicas ? RestoreOutcome.Restore : RestoreOutcome.ChangedByOthers;
    }
}

public enum ExecutionStatus { Held, Created, Applied, Expired, Rejected, Failed, Unsupported }

public sealed record Execution(Guid ProposalId, Guid IncidentId, string ProposalHash, string Kind, string? Target, string? OverrideRef,
    ExecutionStatus Status, string? Message, DateTime? ExpiresAt, DateTime CreatedAt, DateTime UpdatedAt)
{
    public bool IsTerminal => Status is ExecutionStatus.Expired or ExecutionStatus.Rejected or ExecutionStatus.Failed or ExecutionStatus.Unsupported;

    public string? PullRequestUrl { get; init; }

    public ExecutionVerification? Verification { get; init; }

    public static string OverrideName(string proposalHash) => $"p-{proposalHash[..12]}";

    public static (string? Namespace, string? Name, string? Error) ParseOverrideRef(string? value, IReadOnlyCollection<string> namespaces)
    {
        var parts = (value ?? "").Trim().Split('/');
        if (parts is not [var ns, var name] || ns.Length == 0)
            return (null, null, "override must be <namespace>/<name> of a capacity override");
        if (!namespaces.Contains(ns)) return (null, null, $"namespace '{ns}' is not watched ({string.Join(", ", namespaces)})");
        if (name.Length != 14 || !name.StartsWith("p-", StringComparison.Ordinal) || !name[2..].All(char.IsAsciiHexDigitLower))
            return (null, null, $"'{name}' is not the name of an override created by ReapOps (p-<12 hex>)");
        return (ns, name, null);
    }

    public static (ExecutionStatus Status, string? Message) Mirror(CapacityOverride? o) => o is null
        ? (ExecutionStatus.Expired, "the override no longer exists; it was deleted and its ceiling restored")
        : o.Phase switch
        {
            OverridePhase.Applied => (ExecutionStatus.Applied, o.Status?.Message),
            OverridePhase.Expired => (ExecutionStatus.Expired, o.Status?.Message),
            OverridePhase.Rejected => (ExecutionStatus.Rejected, o.Status?.Message),
            OverridePhase.Failed => (ExecutionStatus.Failed, o.Status?.Message),
            OverridePhase.Held => (ExecutionStatus.Created, $"waiting for the controller: {o.Status?.Message}"),
            _ => (ExecutionStatus.Created, null),
        };
}
