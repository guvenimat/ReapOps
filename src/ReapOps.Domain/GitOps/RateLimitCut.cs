using System.Globalization;
using System.Text.RegularExpressions;

namespace ReapOps.Domain.GitOps;

public sealed record RateLimitTarget(string Middleware, IReadOnlyList<string> Paths, int Min);

public sealed partial record RateLimitCut(IReadOnlyList<string> Names, int PerMinute)
{
    [GeneratedRegex(@"\A(?:(?:GET|POST|PUT|PATCH|DELETE)\s+)?(/\S*|[a-z0-9\-]+)\z", RegexOptions.IgnoreCase)]
    private static partial Regex RouteFormat();

    [GeneratedRegex(@"\A[1-9][0-9]{0,6}\z")]
    private static partial Regex RateFormat();

    public string Target => string.Join(", ", Names);

    public string Rate => PerMinute.ToString(CultureInfo.InvariantCulture);

    public string Describe() => $"{Target} limited to {Rate} requests per minute";

    public static (RateLimitCut? Cut, string? Error) Resolve(IReadOnlyDictionary<string, string> parameters,
        IReadOnlyDictionary<string, RateLimitTarget> targets, IReadOnlyCollection<string> namespaces)
    {
        var usable = targets.Where(t => t.Value.Middleware.Split('/') is [var ns, { Length: > 0 }] && namespaces.Contains(ns)).ToDictionary(StringComparer.Ordinal);
        var available = string.Join("; ", usable.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key} ({string.Join(", ", t.Value.Paths)})"));
        var routes = (parameters.GetValueOrDefault("routes") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (routes.Length == 0) return (null, $"routes is required; available: {available}");
        var rate = parameters.GetValueOrDefault("requests_per_minute")?.Trim() ?? "";
        if (!RateFormat().IsMatch(rate)) return (null, "requests_per_minute must be a whole number above 0");
        var perMinute = int.Parse(rate, CultureInfo.InvariantCulture);

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            if (Find(route, usable) is not { } name) return (null, $"route '{route}' has no configured rate limit; available: {available}");
            names.Add(name);
        }
        foreach (var name in names)
            if (perMinute < usable[name].Min)
                return (null, $"{rate} requests per minute is below the minimum {usable[name].Min.ToString(CultureInfo.InvariantCulture)} for {name}");
        return (new RateLimitCut([.. names], perMinute), null);
    }

    public string? NotACut(IReadOnlyDictionary<string, int?> current)
    {
        foreach (var name in Names)
        {
            if (current.GetValueOrDefault(name) is not { } now) return $"the rate limit of {name} does not exist in the cluster";
            if (PerMinute >= now) return $"{Rate} requests per minute does not lower the current limit {now.ToString(CultureInfo.InvariantCulture)} of {name}";
        }
        return null;
    }

    public bool IsLive(IReadOnlyDictionary<string, int?> current) => Names.All(n => current.GetValueOrDefault(n) == PerMinute);

    static string? Find(string route, Dictionary<string, RateLimitTarget> targets)
    {
        if (RouteFormat().Match(route) is not { Success: true } match) return null;
        var value = match.Groups[1].Value;
        if (value[0] != '/') return targets.ContainsKey(value) ? value : null;
        value = value.TrimEnd('*').TrimEnd('/');
        return targets.SelectMany(t => t.Value.Paths.Select(p => (t.Key, Path: p.TrimEnd('/'))))
            .Where(t => value == t.Path || value.StartsWith(t.Path + "/", StringComparison.Ordinal))
            .OrderByDescending(t => t.Path.Length).Select(t => t.Key).FirstOrDefault();
    }
}
