using System.Globalization;

namespace ReapOps.Domain.Incidents;

public enum ThresholdDirection { Above, Below }

public sealed record ThresholdRule(string Name, string Query, double? Warn, double? Critical, ThresholdDirection Direction, TimeSpan For,
    IReadOnlyList<string> LabelKeys, string? Unit = null)
{
    public Severity? Level(double value)
    {
        bool Breached(double? limit) => limit is { } l && (Direction == ThresholdDirection.Above ? value > l : value < l);
        if (Breached(Critical)) return Severity.Critical;
        if (Breached(Warn)) return Severity.Warning;
        return null;
    }

    public string Key(IReadOnlyDictionary<string, string> labels)
    {
        var values = LabelKeys.Select(k => labels.GetValueOrDefault(k, "")).Where(v => v.Length > 0).ToList();
        return values.Count > 0 ? string.Join("/", values) : "all";
    }
}

public sealed record Sample(IReadOnlyDictionary<string, string> Labels, double Value);

public sealed class ThresholdTracker
{
    readonly Dictionary<string, DateTime> _since = [];

    public IReadOnlyList<Condition> Evaluate(string service, ThresholdRule rule, IReadOnlyList<Sample> samples, DateTime now,
        Func<Fingerprint, bool>? alreadyOpen = null)
    {
        var kind = $"threshold:{rule.Name}";
        var prefix = $"{service}|{kind}|";
        var seen = new HashSet<string>();
        var conditions = new List<Condition>();
        foreach (var group in samples.Where(s => double.IsFinite(s.Value)).GroupBy(s => rule.Key(s.Labels)))
        {
            var worst = rule.Direction == ThresholdDirection.Above ? group.MaxBy(s => s.Value)! : group.MinBy(s => s.Value)!;
            if (rule.Level(worst.Value) is not { } severity) continue;
            var id = prefix + group.Key;
            seen.Add(id);
            if (!_since.TryGetValue(id, out var since)) _since[id] = since = now;
            if (now - since < rule.For && alreadyOpen?.Invoke(new Fingerprint(service, kind, group.Key)) != true) continue;
            var limit = severity == Severity.Critical ? rule.Critical!.Value : rule.Warn!.Value;
            var word = rule.Direction == ThresholdDirection.Above ? "above" : "below";
            var evidence = new List<Evidence>
            {
                new("Value", Format(worst.Value, rule.Unit), rule.Query),
                new("Threshold", $"{word} {Format(limit, rule.Unit)} ({severity.ToString().ToLowerInvariant()})"),
                new("Labels", string.Join(", ", worst.Labels.Where(l => l.Key != "__name__").OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key}={l.Value}"))),
            };
            if (rule.For > TimeSpan.Zero) evidence.Add(new Evidence("Held for", $"{(now - since).TotalMinutes:0} min (required {rule.For.TotalMinutes:0} min)"));
            conditions.Add(new Condition(new Fingerprint(service, kind, group.Key), severity,
                $"{service}: {rule.Name} on {group.Key} is {Format(worst.Value, rule.Unit)}, {word} {Format(limit, rule.Unit)}", evidence));
        }
        foreach (var stale in _since.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && !seen.Contains(k)).ToList()) _since.Remove(stale);
        return conditions;
    }

    static string Format(double v, string? unit) =>
        v.ToString(Math.Abs(v) >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture) + (unit is { Length: > 0 } u ? (u == "%" ? "%" : " " + u) : "");
}
