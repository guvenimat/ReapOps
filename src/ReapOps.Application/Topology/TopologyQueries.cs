using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.Nodes;
using ReapOps.Application.Ports;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;
using ReapOps.Domain.Nodes;
using ReapOps.Domain.Topology;

namespace ReapOps.Application.Topology;

public interface ITopologyReader
{
    Task<IReadOnlyList<WorkloadState>> WorkloadsAsync(string @namespace, CancellationToken ct);
    Task<IReadOnlyList<HpaInfo>> AutoscalersAsync(string @namespace, CancellationToken ct);
}

public sealed record HpaBadge(int Min, int Max, int Current, int Desired, int? OriginalMax, DateTime? OverrideExpiresAt);

public sealed record PodSpot(string Name, string? Node, string Phase, string? Reason);

public sealed record TopologyNode(string Name, bool Ready, IReadOnlyList<string> Pressures, NodeUsage Usage, int Incidents, Severity? Severity,
    IReadOnlyList<string> IncidentKinds);

public sealed record TopologyWorkload(string Id, string Namespace, string Name, string Kind, string Role, int Replicas, int Ready, HpaBadge? Hpa,
    string? Service, IReadOnlyList<PodSpot> Pods, string? PrimaryNode, int Incidents, Severity? Severity, IReadOnlyList<string> IncidentKinds);

public sealed record TopologyEdge(string Id, string From, string To, string Kind, IReadOnlyList<string> Sources, double? Rps, double? ErrorRatio,
    double? P95Ms, string Client, string Server, string MetricSource);

public sealed record TopologyView(DateTime At, IReadOnlyList<string> Namespaces, IReadOnlyList<TopologyNode> Nodes,
    IReadOnlyList<TopologyWorkload> Workloads, IReadOnlyList<TopologyEdge> Edges, IReadOnlyList<string> Warnings);

public sealed record IncidentTarget(string Kind, string Id);

public sealed class TopologyQueries(ITopologyReader reader, NodeQueries nodes, IMetricsReader metrics, IIncidentReader incidents,
    IExecutionReader executions, MonitoringOptions monitoring, IClock clock)
{
    public const string ServiceGraphRate = "sum by (client, server, connection_type) (rate(traces_service_graph_request_total[5m]))";
    public const string ServiceGraphFailed = "sum by (client, server) (rate(traces_service_graph_request_failed_total[5m]))";
    public const string ServiceGraphP95 =
        "histogram_quantile(0.95, sum by (client, server, le) (rate(traces_service_graph_request_server_seconds_bucket[5m])))";

    static readonly (string Metric, string Type)[] ClientMetrics =
    [
        ("http_client_request_duration_seconds", "http"),
        ("db_client_operation_duration_seconds", "database"),
    ];

    public static string ClientRate(string metric) => $"sum by (service_name, server_address) (rate({metric}_count[5m]))";
    public static string ClientErrors(string metric) => $"sum by (service_name, server_address) (rate({metric}_count{{error_type!=\"\"}}[5m]))";
    public static string ClientP95(string metric) =>
        $"histogram_quantile(0.95, sum by (service_name, server_address, le) (rate({metric}_bucket[5m])))";

    public IReadOnlyList<string> Namespaces => nodes.Namespaces;

    public async Task<TopologyView> BuildAsync(string? onlyNamespace, CancellationToken ct)
    {
        var namespaces = Namespaces.Where(n => onlyNamespace is null or "" || n == onlyNamespace).ToList();
        if (onlyNamespace is { Length: > 0 } && namespaces.Count == 0)
            throw new DomainException("topology.namespace", $"namespace must be one of: {string.Join(", ", Namespaces)}");
        var warnings = new List<string>();
        var report = await nodes.StatusAsync(ct);
        var workloads = new List<WorkloadState>();
        var hpas = new List<(string Namespace, HpaInfo Hpa)>();
        foreach (var ns in namespaces)
        {
            workloads.AddRange(await reader.WorkloadsAsync(ns, ct));
            hpas.AddRange((await reader.AutoscalersAsync(ns, ct)).Select(h => (ns, h)));
        }
        var hide = monitoring.Topology.Hide.ToHashSet(StringComparer.Ordinal);
        workloads = workloads.Where(w => !hide.Contains(w.Name) && !hide.Contains($"{w.Namespace}/{w.Name}")).ToList();
        var ids = workloads.Select(w => (w.Namespace, w.Name)).ToHashSet();
        var aliases = Aliases(ids);
        var names = new NameResolver(ids, aliases);
        var roles = workloads.ToDictionary(w => Id(w.Namespace, w.Name),
            w => WorkloadRoles.Infer(w.Images, w.Name, monitoring.Topology.Components.FirstOrDefault(c => Matches(c, w))?.Role));

        var pods = report.Nodes.SelectMany(n => n.Pods).Concat(report.Unscheduled).Where(p => namespaces.Contains(p.Namespace)).ToList();
        var overrides = await ActiveOverridesAsync(ct);
        var attributed = Attribute(await incidents.ActiveAsync(ct), report, workloads, pods);

        var nodeViews = report.Nodes.Select(n =>
        {
            var mine = attributed.Where(a => a.Target == new IncidentTarget("node", n.Node.Name)).ToList();
            var (count, worst) = TopologyRules.Summarize(mine.Select(a => a.Severity));
            var pressures = n.Node.Conditions.Where(c => c.Key != "Ready" && c.Value == "True").Select(c => c.Key).Order(StringComparer.Ordinal).ToList();
            return new TopologyNode(n.Node.Name, n.Node.IsReady, pressures, n.Usage, count, worst, Kinds(mine));
        }).ToList();

        var workloadViews = workloads.Select(w =>
        {
            var id = Id(w.Namespace, w.Name);
            var mine = pods.Where(p => p.Namespace == w.Namespace && p.Workload == w.Name).ToList();
            var primary = mine.Where(p => p.Node is not null).GroupBy(p => p.Node!).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key).FirstOrDefault();
            var hpa = hpas.FirstOrDefault(h => h.Namespace == w.Namespace && h.Hpa.Target == w.Name).Hpa;
            HpaBadge? badge = hpa is null ? null : new HpaBadge(hpa.Min, hpa.Max, hpa.Current, hpa.Desired, hpa.OriginalMax,
                overrides.GetValueOrDefault($"{w.Namespace}/{hpa.Name}"));
            var own = attributed.Where(a => a.Target == new IncidentTarget("workload", id)).ToList();
            var (count, worst) = TopologyRules.Summarize(own.Select(a => a.Severity));
            return new TopologyWorkload(id, w.Namespace, w.Name, w.Kind, roles[id], w.Replicas, w.Ready, badge, ServiceName(w, aliases),
                mine.Select(p => new PodSpot(p.Name, p.Node, p.Phase, p.Reason)).ToList(), primary, count, worst, Kinds(own));
        }).ToList();

        var samples = new List<EdgeSample>();
        await CollectAsync(samples, warnings, ct);
        var configured = monitoring.Topology.Dependencies
            .Select(d => (From: names.Resolve(d.From), To: names.Resolve(d.To), Kind: d.Kind))
            .Where(d => d.From is not null && d.To is not null)
            .Select(d => (d.From!, d.To!, string.IsNullOrWhiteSpace(d.Kind) ? "http" : d.Kind));
        var edges = TopologyRules.Merge(samples, names, roles, configured)
            .Select(e => new TopologyEdge($"{e.From}>{e.To}", e.From, e.To, e.Kind, e.Sources, e.Rps, e.ErrorRatio, e.P95Ms, e.Client, e.Server, e.MetricSource))
            .ToList();
        return new TopologyView(clock.UtcNow, Namespaces, nodeViews, workloadViews, edges, warnings);
    }

    static string Id(string ns, string name) => $"{ns}/{name}";

    static List<string> Kinds(List<(IncidentTarget Target, Severity Severity, string Kind)> list) =>
        list.Select(a => a.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    static bool Matches(TopologyComponent c, WorkloadState w) =>
        c.Workload == w.Name && (c.Namespace is null or "" || c.Namespace == w.Namespace);

    Dictionary<string, string> Aliases(HashSet<(string Namespace, string Name)> ids)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in monitoring.Services)
            if (s.Namespace is { Length: > 0 } ns && s.Workload is { Length: > 0 } wl && ids.Contains((ns, wl))) aliases[s.Name] = Id(ns, wl);
        foreach (var c in monitoring.Topology.Components)
        {
            var match = ids.Where(i => i.Name == c.Workload && (c.Namespace is null or "" || c.Namespace == i.Namespace)).ToList();
            if (match.Count == 1 && c.Name.Length > 0) aliases[c.Name] = Id(match[0].Namespace, match[0].Name);
        }
        return aliases;
    }

    static string? ServiceName(WorkloadState w, Dictionary<string, string> aliases)
    {
        var id = Id(w.Namespace, w.Name);
        return aliases.Where(a => a.Value == id).Select(a => a.Key).OrderBy(k => k.Length).FirstOrDefault();
    }

    async Task<Dictionary<string, DateTime?>> ActiveOverridesAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        foreach (var e in await executions.OpenAsync(ct))
            if (e.Status == ExecutionStatus.Applied && e.OverrideRef is not null && e.Target is { } target) result[target] = e.ExpiresAt;
        return result;
    }

    List<(IncidentTarget Target, Severity Severity, string Kind)> Attribute(IReadOnlyList<Incident> active, NodeReport report, List<WorkloadState> workloads,
        List<PodPlacement> pods)
    {
        var nodeNames = report.Nodes.Select(n => n.Node.Name).ToHashSet(StringComparer.Ordinal);
        var workloadIds = workloads.Select(w => (w.Namespace, w.Name)).ToHashSet();
        var podWorkloads = pods.ToDictionary(p => $"{p.Namespace}/{p.Name}", p => Id(p.Namespace, p.Workload), StringComparer.Ordinal);
        var services = monitoring.Services.ToDictionary(s => s.Name, s => (s.Namespace, s.Workload), StringComparer.Ordinal);
        var list = new List<(IncidentTarget, Severity, string)>();
        foreach (var i in active)
            if (Target(i.Fingerprint, nodeNames, workloadIds, podWorkloads, services) is { } t) list.Add((t, i.Severity, i.Fingerprint.Kind));
        return list;
    }

    public static IncidentTarget? Target(Fingerprint f, IReadOnlySet<string> nodeNames, IReadOnlySet<(string Namespace, string Name)> workloads,
        IReadOnlyDictionary<string, string> podWorkloads, IReadOnlyDictionary<string, (string? Namespace, string? Workload)> services)
    {
        if (f.Kind == DetectIncidents.SignalUnavailable) return null;
        if (f.Service == NodeRules.Service)
        {
            if (nodeNames.Contains(f.Key)) return new IncidentTarget("node", f.Key);
            if (podWorkloads.TryGetValue(f.Key, out var owner)) return new IncidentTarget("workload", owner);
            var slash = f.Key.IndexOf('/');
            if (slash > 0 && workloads.Contains((f.Key[..slash], f.Key[(slash + 1)..]))) return new IncidentTarget("workload", f.Key);
            return null;
        }
        if (!services.TryGetValue(f.Service, out var s) || s.Namespace is not { Length: > 0 } ns) return null;
        if (workloads.Contains((ns, f.Key))) return new IncidentTarget("workload", Id(ns, f.Key));
        return s.Workload is { Length: > 0 } wl && workloads.Contains((ns, wl)) ? new IncidentTarget("workload", Id(ns, wl)) : null;
    }

    async Task CollectAsync(List<EdgeSample> samples, List<string> warnings, CancellationToken ct)
    {
        var graph = await TryAsync(ServiceGraphRate, warnings, ct);
        if (graph is { Count: > 0 })
        {
            var failed = Index(await TryAsync(ServiceGraphFailed, warnings, ct), "client", "server");
            var p95 = Index(await TryAsync(ServiceGraphP95, warnings, ct), "client", "server");
            foreach (var s in graph)
            {
                var key = (s.Labels.GetValueOrDefault("client", ""), s.Labels.GetValueOrDefault("server", ""));
                samples.Add(new EdgeSample(key.Item1, key.Item2, s.Labels.GetValueOrDefault("connection_type"), EdgeSources.ServiceGraph, s.Value,
                    Ratio(failed.GetValueOrDefault(key), s.Value), Ms(p95.GetValueOrDefault(key))));
            }
        }
        foreach (var (metric, type) in ClientMetrics)
        {
            var rate = await TryAsync(ClientRate(metric), warnings, ct);
            if (rate is not { Count: > 0 }) continue;
            var errors = Index(await TryAsync(ClientErrors(metric), warnings, ct), "service_name", "server_address");
            var p95 = Index(await TryAsync(ClientP95(metric), warnings, ct), "service_name", "server_address");
            foreach (var s in rate)
            {
                var key = (s.Labels.GetValueOrDefault("service_name", ""), s.Labels.GetValueOrDefault("server_address", ""));
                samples.Add(new EdgeSample(key.Item1, key.Item2, type == "database" ? "database" : null, EdgeSources.ClientMetrics, s.Value,
                    Ratio(errors.GetValueOrDefault(key) ?? 0, s.Value), Ms(p95.GetValueOrDefault(key))));
            }
        }
    }

    static double? Ratio(double? part, double total) => part is null ? null : total > 0 ? Math.Clamp(part.Value / total, 0, 1) : 0;

    static double? Ms(double? seconds) => seconds is { } s && double.IsFinite(s) ? Math.Round(s * 1000, 1) : null;

    static Dictionary<(string, string), double?> Index(IReadOnlyList<Sample>? samples, string a, string b) =>
        (samples ?? []).GroupBy(s => (s.Labels.GetValueOrDefault(a, ""), s.Labels.GetValueOrDefault(b, "")))
            .ToDictionary(g => g.Key, g => (double?)g.Sum(s => s.Value));

    async Task<IReadOnlyList<Sample>?> TryAsync(string query, List<string> warnings, CancellationToken ct)
    {
        try
        {
            return await metrics.VectorAsync(query, null, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (warnings.Count < 5) warnings.Add($"Edge metrics unavailable: {ex.Message}");
            return null;
        }
    }
}
