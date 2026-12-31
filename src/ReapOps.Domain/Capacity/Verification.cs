using System.Globalization;
using ReapOps.Domain.Agent;

namespace ReapOps.Domain.Capacity;

public enum VerificationStatus { Verifying, Verified, NotImproved, Worse, Inconclusive }

public sealed record ExecutionVerification(VerificationStatus Status, DateTime StartedAt, DateTime EndsAt, string? Detail, DateTime? DecidedAt,
    Guid? FollowUpProposalId)
{
    public bool IsDecided => Status != VerificationStatus.Verifying;

    public bool Failed => Status is VerificationStatus.NotImproved or VerificationStatus.Worse;

    public TimeSpan Window => EndsAt - StartedAt;

    public DateTime SettledFrom => StartedAt + Window / 5;

    public DateTime QuietFrom => EndsAt - Window / 3;

    public static ExecutionVerification? Start(DateTime now, TimeSpan window, DateTime? changeEndsAt)
    {
        var end = changeEndsAt is { } at && at < now + window ? at : now + window;
        if (end <= now) return null;
        var minutes = (end - now).TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture);
        return new(VerificationStatus.Verifying, now, end, $"watching the incident's signal for {minutes} minutes", null, null);
    }

    public ExecutionVerification Decide(VerificationStatus status, string detail, DateTime now) =>
        this with { Status = status, Detail = detail, DecidedAt = now };

    public static string Name(VerificationStatus s) => s switch
    {
        VerificationStatus.Verifying => "verifying",
        VerificationStatus.Verified => "verified",
        VerificationStatus.NotImproved => "not_improved",
        VerificationStatus.Worse => "worse",
        _ => "inconclusive",
    };

    public static VerificationStatus Parse(string value) => value switch
    {
        "verifying" => VerificationStatus.Verifying,
        "verified" => VerificationStatus.Verified,
        "not_improved" => VerificationStatus.NotImproved,
        "worse" => VerificationStatus.Worse,
        "inconclusive" => VerificationStatus.Inconclusive,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown verification status"),
    };
}

public sealed record OtherIncident(string Fingerprint, string Kind, string Title, DateTime OpenedAt, DateTime? ResolvedAt);

public sealed record RecentBurn(double? Rate, double Limit, TimeSpan Window);

public sealed record SignalReading(string Fingerprint, DateTime? ClearedAt, DateTime? ResolvedAt, IReadOnlyList<DateTime> Escalations,
    IReadOnlyList<OtherIncident> SameService, RecentBurn? Burn = null);

public static class VerificationRules
{
    public const string SignalUnavailableKind = "signal_unavailable";
    public const string AnomalyPrefix = "anomaly:";

    public static bool Verifies(string actionId) => actionId != ActionCatalog.EndCapacityOverride;

    public static bool ProposesEnd(string actionId) => actionId == ActionCatalog.RaiseMaxReplicas;

    public static (VerificationStatus Status, string Detail)? Judge(ExecutionVerification v, SignalReading r, DateTime now)
    {
        var finished = now >= v.EndsAt;
        var escalated = r.Escalations.Where(at => at >= v.SettledFrom).Order().ToList();
        if (escalated.Count > 0) return (VerificationStatus.Worse, $"the incident escalated at {Time(escalated[0])}, after the change");
        var other = r.SameService
            .Where(o => o.Fingerprint != r.Fingerprint && o.Kind != SignalUnavailableKind && !o.Kind.StartsWith(AnomalyPrefix, StringComparison.Ordinal))
            .Where(o => o.OpenedAt >= v.SettledFrom || (finished && o.OpenedAt >= v.StartedAt && o.ResolvedAt is null))
            .MinBy(o => o.OpenedAt);
        if (other is not null) return (VerificationStatus.Worse, $"a new incident opened on the same service at {Time(other.OpenedAt)}: {other.Title}");
        if (!finished) return null;

        var minutes = Minutes(v.Window);
        if (r.SameService.Any(o => o.Kind == SignalUnavailableKind && o.OpenedAt <= v.EndsAt && (o.ResolvedAt is null || o.ResolvedAt >= v.QuietFrom)))
            return (VerificationStatus.Inconclusive, "the service's signals could not be read during the window");
        if ((r.ClearedAt ?? r.ResolvedAt) is { } earlier && earlier < v.StartedAt)
        {
            var again = r.SameService.Where(o => o.Fingerprint == r.Fingerprint && o.OpenedAt >= v.StartedAt).MinBy(o => o.OpenedAt);
            return again is not null
                ? (VerificationStatus.NotImproved, $"the same condition opened again at {Time(again.OpenedAt)}")
                : (VerificationStatus.Inconclusive, $"the condition was already gone at {Time(earlier)}, before the change was applied, so the window cannot show whether the change helped");
        }
        if (r.ClearedAt is { } cleared && cleared <= v.QuietFrom)
            return (VerificationStatus.Verified, $"the condition cleared at {Time(cleared)} and stayed clear until the end of the {minutes}-minute window");
        if (r.Burn is { } burn)
        {
            if (burn.Rate is not { } rate)
                return (VerificationStatus.Inconclusive, $"there is no traffic data for the last {Minutes(burn.Window)} minutes");
            var reading = $"the burn rate over the last {Minutes(burn.Window)} minutes is {Number(rate)}x";
            return rate < burn.Limit
                ? (VerificationStatus.Verified, $"{reading}, below the lowest alerting level of {Number(burn.Limit)}x; the longer alert windows may still be catching up")
                : (VerificationStatus.NotImproved, $"{reading}, still at or above the alerting level of {Number(burn.Limit)}x");
        }
        if (r.SameService.Where(o => o.Fingerprint == r.Fingerprint && o.OpenedAt >= v.StartedAt).MinBy(o => o.OpenedAt) is { } reopened)
            return (VerificationStatus.NotImproved, $"the same condition opened again at {Time(reopened.OpenedAt)}");
        if (r.ClearedAt is { } late)
            return (VerificationStatus.Inconclusive, $"the condition cleared only at {Time(late)}, too late in the {minutes}-minute window to confirm it");
        if (r.ResolvedAt is { } resolved)
            return resolved <= v.QuietFrom
                ? (VerificationStatus.Verified, $"the incident was resolved by hand at {Time(resolved)} and the condition did not return")
                : (VerificationStatus.Inconclusive, $"the incident was resolved by hand at {Time(resolved)}, too late in the {minutes}-minute window to confirm it");
        return (VerificationStatus.NotImproved, $"the condition was still present at the end of the {minutes}-minute window");
    }

    static string Time(DateTime at) => at.ToString("HH:mm 'UTC'", CultureInfo.InvariantCulture);

    static string Minutes(TimeSpan t) => Number(t.TotalMinutes);

    static string Number(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
}
