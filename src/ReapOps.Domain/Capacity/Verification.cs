using System.Globalization;
using ReapOps.Domain.Agent;

namespace ReapOps.Domain.Capacity;

public enum VerificationStatus { Verifying, Verified, NotImproved, Worse }

public sealed record ExecutionVerification(VerificationStatus Status, DateTime StartedAt, DateTime EndsAt, string? Detail, DateTime? DecidedAt,
    Guid? FollowUpProposalId)
{
    public bool IsDecided => Status != VerificationStatus.Verifying;

    public bool Failed => Status is VerificationStatus.NotImproved or VerificationStatus.Worse;

    public TimeSpan Window => EndsAt - StartedAt;

    public DateTime QuietFrom => EndsAt - Window / 3;

    public static ExecutionVerification Start(DateTime now, TimeSpan window) =>
        new(VerificationStatus.Verifying, now, now + window, $"watching the incident's signal for {window.TotalMinutes:0.#} minutes", null, null);

    public ExecutionVerification Decide(VerificationStatus status, string detail, DateTime now) =>
        this with { Status = status, Detail = detail, DecidedAt = now };

    public static string Name(VerificationStatus s) => s switch
    {
        VerificationStatus.Verifying => "verifying",
        VerificationStatus.Verified => "verified",
        VerificationStatus.NotImproved => "not_improved",
        _ => "worse",
    };

    public static VerificationStatus Parse(string value) => value switch
    {
        "verifying" => VerificationStatus.Verifying,
        "verified" => VerificationStatus.Verified,
        "not_improved" => VerificationStatus.NotImproved,
        "worse" => VerificationStatus.Worse,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown verification status"),
    };
}

public sealed record OtherIncident(string Fingerprint, string Kind, string Title, DateTime OpenedAt, DateTime? ResolvedAt);

public sealed record SignalReading(DateTime? ClearedAt, bool Resolved, string? Resolution, IReadOnlyList<DateTime> Escalations,
    IReadOnlyList<OtherIncident> SameService, string Fingerprint);

public static class VerificationRules
{
    public const string SignalUnavailableKind = "signal_unavailable";

    public static bool Verifies(string actionId) => actionId != ActionCatalog.EndCapacityOverride;

    public static bool ProposesEnd(string actionId) => actionId == ActionCatalog.RaiseMaxReplicas;

    public static (VerificationStatus Status, string Detail)? Judge(ExecutionVerification v, SignalReading r, DateTime now)
    {
        var escalated = r.Escalations.Where(at => at >= v.StartedAt).Order().ToList();
        if (escalated.Count > 0) return (VerificationStatus.Worse, $"the incident escalated at {Time(escalated[0])}, after the change");
        var others = r.SameService.Where(o => o.OpenedAt >= v.StartedAt && o.Fingerprint != r.Fingerprint && o.Kind != SignalUnavailableKind)
            .OrderBy(o => o.OpenedAt).ToList();
        if (others.Count > 0)
            return (VerificationStatus.Worse, $"a new incident opened on the same service at {Time(others[0].OpenedAt)}: {others[0].Title}");
        if (now < v.EndsAt) return null;
        var minutes = v.Window.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture);
        var quiet = (v.Window / 3).TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture);
        if (r.SameService.Where(o => o.Fingerprint == r.Fingerprint && o.OpenedAt >= v.StartedAt).OrderBy(o => o.OpenedAt).FirstOrDefault() is { } again)
            return (VerificationStatus.NotImproved, $"the same condition opened again at {Time(again.OpenedAt)}");
        if (r.SameService.Any(o => o.Kind == SignalUnavailableKind && o.OpenedAt <= v.EndsAt && (o.ResolvedAt is null || o.ResolvedAt >= v.QuietFrom)))
            return (VerificationStatus.NotImproved, "could not confirm an improvement: the service's metrics were unavailable during the window");
        if (r.ClearedAt is { } cleared && cleared <= v.QuietFrom)
            return (VerificationStatus.Verified, $"the condition cleared at {Time(cleared)} and stayed clear for the last {quiet} minutes of the {minutes}-minute window");
        if (r.ClearedAt is { } late)
            return (VerificationStatus.NotImproved, $"the condition cleared only at {Time(late)}, inside the last {quiet} minutes of the {minutes}-minute window");
        return (VerificationStatus.NotImproved, r.Resolved
            ? $"the incident was resolved by hand ({r.Resolution}) before its condition cleared"
            : $"the condition was still present at the end of the {minutes}-minute window");
    }

    static string Time(DateTime at) => at.ToString("HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
