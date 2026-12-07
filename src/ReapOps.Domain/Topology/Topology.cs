using ReapOps.Domain.Incidents;

namespace ReapOps.Domain.Topology;

public sealed record HpaInfo(string Name, string Target, int Min, int Max, int Current, int Desired, int? OriginalMax);

public sealed record WorkloadState(string Namespace, string Name, string Kind, int Replicas, int Ready, IReadOnlyList<string> Images);

public sealed record EdgeSample(string Client, string Server, string? ConnectionType, string Source, double? Rps, double? ErrorRatio, double? P95Ms);

public sealed record ResolvedEdge(string From, string To, string Kind, IReadOnlyList<string> Sources, double? Rps, double? ErrorRatio, double? P95Ms,
    string Client, string Server, string MetricSource);

public static class EdgeSources
{
    public const string ServiceGraph = "service_graph";
    public const string ClientMetrics = "client_metrics";
    public const string Config = "config";
}

public static class WorkloadRoles
{
    public const string Service = "service";
    public const string Web = "web";
    public const string Database = "database";
    public const string Cache = "cache";
    public const string Search = "search";
    public const string Queue = "queue";
    public const string Telemetry = "telemetry";
    public const string Mail = "mail";

    public static readonly IReadOnlyList<string> All = [Service, Web, Database, Cache, Search, Queue, Telemetry, Mail];

    static readonly (string Pattern, string Role)[] ImageHints =
    [
        ("postgres", Database), ("mysql", Database), ("mariadb", Database), ("mongo", Database),
        ("redis", Cache), ("valkey", Cache), ("memcached", Cache),
        ("opensearch", Search), ("elasticsearch", Search),
        ("rabbitmq", Queue), ("kafka", Queue), ("nats", Queue),
        ("otel-lgtm", Telemetry), ("grafana", Telemetry), ("prometheus", Telemetry), ("opentelemetry-collector", Telemetry),
        ("kube-state-metrics", Telemetry), ("mailpit", Mail), ("mailhog", Mail),
        ("storefront", Web), ("backoffice", Web), ("nginx", Web),
    ];

    public static string Infer(IReadOnlyList<string> images, string name, string? configured)
    {
        if (configured is { Length: > 0 } c && All.Contains(c)) return c;
        foreach (var (pattern, role) in ImageHints)
            if (images.Any(i => ImageName(i).Contains(pattern, StringComparison.OrdinalIgnoreCase)) || name.Equals(pattern, StringComparison.OrdinalIgnoreCase))
                return role;
        return Service;
    }

    static string ImageName(string image)
    {
        var slash = image.LastIndexOf('/');
        var tail = slash >= 0 ? image[(slash + 1)..] : image;
        var colon = tail.IndexOf(':');
        return colon >= 0 ? tail[..colon] : tail;
    }

    public static string EdgeKind(string? connectionType, string targetRole) => connectionType switch
    {
        "database" => "db",
        "messaging_system" => "queue",
        _ => targetRole switch
        {
            Database => "db",
            Cache => "cache",
            Search => "search",
            Queue => "queue",
            _ => "http",
        },
    };
}

public sealed class NameResolver(IReadOnlyCollection<(string Namespace, string Name)> workloads, IReadOnlyDictionary<string, string> aliases)
{
    public string? Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (aliases.TryGetValue(name, out var id)) return id;
        var host = name.Split(':')[0];
        var parts = host.Split('.');
        if (parts.Length >= 2 && workloads.Contains((parts[1], parts[0]))) return $"{parts[1]}/{parts[0]}";
        var exact = workloads.Where(w => w.Name == host).ToList();
        if (exact.Count == 1) return $"{exact[0].Namespace}/{exact[0].Name}";
        foreach (var w in workloads)
            if (host == $"{w.Namespace}-{w.Name}") return $"{w.Namespace}/{w.Name}";
        return null;
    }
}

public static class TopologyRules
{
    public static IReadOnlyList<ResolvedEdge> Merge(IEnumerable<EdgeSample> samples, NameResolver names, IReadOnlyDictionary<string, string> roles,
        IEnumerable<(string From, string To, string Kind)> configured)
    {
        var byPair = new Dictionary<(string From, string To), List<(EdgeSample Sample, string? Kind)>>();
        foreach (var s in samples)
        {
            if (names.Resolve(s.Client) is not { } from || names.Resolve(s.Server) is not { } to || from == to) continue;
            if (roles.GetValueOrDefault(to) == WorkloadRoles.Telemetry) continue;
            var kind = WorkloadRoles.EdgeKind(s.ConnectionType, roles.GetValueOrDefault(to, WorkloadRoles.Service));
            if (!byPair.TryGetValue((from, to), out var list)) byPair[(from, to)] = list = [];
            list.Add((s, kind));
        }
        var result = new List<ResolvedEdge>();
        foreach (var ((from, to), list) in byPair)
        {
            var ordered = list.OrderBy(x => x.Sample.Source == EdgeSources.ServiceGraph ? 0 : 1).ToList();
            var primary = ordered.FirstOrDefault(x => x.Sample.Rps is > 0).Sample ?? ordered[0].Sample;
            var kind = ordered.Select(x => x.Kind).FirstOrDefault(k => k != "http") ?? "http";
            result.Add(new ResolvedEdge(from, to, kind, list.Select(x => x.Sample.Source).Distinct().Order(StringComparer.Ordinal).ToList(),
                primary.Rps, primary.ErrorRatio ?? ordered.Select(x => x.Sample.ErrorRatio).FirstOrDefault(e => e is not null),
                primary.P95Ms ?? ordered.Select(x => x.Sample.P95Ms).FirstOrDefault(p => p is not null), primary.Client, primary.Server, primary.Source));
        }
        foreach (var (from, to, kind) in configured)
        {
            var i = result.FindIndex(e => e.From == from && e.To == to);
            if (i >= 0) result[i] = result[i] with { Sources = [.. result[i].Sources, EdgeSources.Config] };
            else result.Add(new ResolvedEdge(from, to, kind, [EdgeSources.Config], null, null, null, "", "", EdgeSources.Config));
        }
        return result.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToList();
    }

    public static (int Count, Severity? Worst) Summarize(IEnumerable<Severity> severities)
    {
        var list = severities.ToList();
        return (list.Count, list.Count == 0 ? null : list.Max());
    }
}
