using System.Text.RegularExpressions;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Common;

namespace ReapOps.Application.Nodes;

public sealed record SeriesDefinition(string Id, string Scope, string Unit, string Template);

public sealed record MetricRange(string Series, string Unit, DateTime Start, DateTime End, int StepSeconds, IReadOnlyList<MetricSeries> Data);

public sealed record EdgeRef(string Client, string Server, string Source);

public sealed partial class MetricRanges(IMetricsReader metrics, MonitoringOptions monitoring, IClock clock)
{
    public const int DefaultMinutes = 60;
    public const int MaxMinutes = 7 * 24 * 60;
    const string Fs = """fstype!~"tmpfs|overlay|squashfs" """;
    const string Graph = """client="{client}",server="{server}" """;
    const string Http = """service_name="{client}",server_address="{server}" """;

    public static readonly IReadOnlyList<SeriesDefinition> Catalog =
    [
        new("node_cpu", "node", "%", """100 * (1 - avg by (instance) (rate(node_cpu_seconds_total{mode="idle",instance="{node}"}[5m])))"""),
        new("node_memory", "node", "%", """100 * (1 - node_memory_MemAvailable_bytes{instance="{node}"} / node_memory_MemTotal_bytes{instance="{node}"})"""),
        new("node_disk", "node", "%", "100 * (1 - min by (instance) (node_filesystem_avail_bytes{instance=\"{node}\"," + Fs.Trim() + "} / node_filesystem_size_bytes{instance=\"{node}\"," + Fs.Trim() + "}))"),
        new("workload_cpu", "workload", "cores", """sum(rate(container_cpu_usage_seconds_total{namespace="{namespace}",pod=~"{workload}-.*",container!=""}[5m]))"""),
        new("workload_memory", "workload", "bytes", """sum(container_memory_working_set_bytes{namespace="{namespace}",pod=~"{workload}-.*",container!=""})"""),
        new("workload_restarts", "workload", "restarts", """sum(increase(kube_pod_container_status_restarts_total{namespace="{namespace}",pod=~"{workload}-.*"}[15m]))"""),
        new("workload_rps", "workload", "requests/s", """sum(rate(http_server_request_duration_seconds_count{service_name="{service}"}[5m]))"""),
        new("workload_error_ratio", "workload", "ratio", """(sum(rate(http_server_request_duration_seconds_count{service_name="{service}",http_response_status_code=~"5.."}[5m])) or vector(0)) / sum(rate(http_server_request_duration_seconds_count{service_name="{service}"}[5m]))"""),
        new("workload_latency_p95", "workload", "ms", """1000 * histogram_quantile(0.95, sum by (le) (rate(http_server_request_duration_seconds_bucket{service_name="{service}"}[5m])))"""),
        new("edge_rps", "edge", "requests/s", ""),
        new("edge_error_ratio", "edge", "ratio", ""),
        new("edge_p95", "edge", "ms", ""),
    ];

    static readonly Dictionary<(string Series, string Source), string> EdgeTemplates = new()
    {
        [("edge_rps", "service_graph")] = "sum(rate(traces_service_graph_request_total{" + Graph.Trim() + "}[5m]))",
        [("edge_error_ratio", "service_graph")] = "(sum(rate(traces_service_graph_request_failed_total{" + Graph.Trim() + "}[5m])) or vector(0)) / sum(rate(traces_service_graph_request_total{" + Graph.Trim() + "}[5m]))",
        [("edge_p95", "service_graph")] = "1000 * histogram_quantile(0.95, sum by (le) (rate(traces_service_graph_request_server_seconds_bucket{" + Graph.Trim() + "}[5m])))",
        [("edge_rps", "client_metrics")] = "sum(rate(http_client_request_duration_seconds_count{" + Http.Trim() + "}[5m])) or sum(rate(db_client_operation_duration_seconds_count{" + Http.Trim() + "}[5m]))",
        [("edge_error_ratio", "client_metrics")] = "(sum(rate(http_client_request_duration_seconds_count{" + Http.Trim() + ",error_type!=\"\"}[5m])) or sum(rate(db_client_operation_duration_seconds_count{" + Http.Trim() + ",error_type!=\"\"}[5m])) or vector(0)) / (sum(rate(http_client_request_duration_seconds_count{" + Http.Trim() + "}[5m])) or sum(rate(db_client_operation_duration_seconds_count{" + Http.Trim() + "}[5m])))",
        [("edge_p95", "client_metrics")] = "1000 * (histogram_quantile(0.95, sum by (le) (rate(http_client_request_duration_seconds_bucket{" + Http.Trim() + "}[5m]))) or histogram_quantile(0.95, sum by (le) (rate(db_client_operation_duration_seconds_bucket{" + Http.Trim() + "}[5m]))))",
    };

    [GeneratedRegex("^[a-z0-9]([-a-z0-9.]{0,251}[a-z0-9])?$")]
    private static partial Regex DnsName();

    [GeneratedRegex("^[A-Za-z0-9]([-A-Za-z0-9._]{0,251}[A-Za-z0-9])?$")]
    private static partial Regex PeerName();

    public string Query(string? series, string? node, string? workload, EdgeRef? edge = null)
    {
        var definition = Catalog.FirstOrDefault(s => s.Id == series)
            ?? throw new DomainException("metrics.series", $"Unknown series; allowed: {string.Join(", ", Catalog.Select(s => s.Id))}");
        if (definition.Scope == "node")
        {
            if (node is null || !DnsName().IsMatch(node)) throw new DomainException("metrics.node", "node must be a node name");
            return definition.Template.Replace("{node}", node, StringComparison.Ordinal);
        }
        if (definition.Scope == "edge")
        {
            if (edge is null || !PeerName().IsMatch(edge.Client) || !PeerName().IsMatch(edge.Server))
                throw new DomainException("metrics.edge", "client and server must be service or host names");
            if (!EdgeTemplates.TryGetValue((definition.Id, edge.Source), out var template))
                throw new DomainException("metrics.edge", "source must be service_graph or client_metrics");
            return template.Replace("{client}", edge.Client, StringComparison.Ordinal).Replace("{server}", edge.Server, StringComparison.Ordinal);
        }
        var (ns, name, service) = ResolveWorkload(workload);
        if (definition.Template.Contains("{namespace}", StringComparison.Ordinal) && (ns is null || name is null))
            throw new DomainException("metrics.workload", $"{workload} has no namespace and workload configured");
        if (definition.Template.Contains("{service}", StringComparison.Ordinal) && !PeerName().IsMatch(service))
            throw new DomainException("metrics.workload", $"{service} is not a valid service name");
        return definition.Template.Replace("{namespace}", ns ?? "", StringComparison.Ordinal)
            .Replace("{workload}", name ?? "", StringComparison.Ordinal)
            .Replace("{service}", service, StringComparison.Ordinal);
    }

    (string? Namespace, string? Name, string Service) ResolveWorkload(string? workload)
    {
        var slash = workload?.IndexOf('/') ?? -1;
        if (workload is not null && slash > 0)
        {
            var ns = workload[..slash];
            var name = workload[(slash + 1)..];
            var watched = monitoring.Services.Select(s => s.Namespace).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (!watched.Contains(ns) || !DnsName().IsMatch(ns) || !DnsName().IsMatch(name))
                throw new DomainException("metrics.workload", "workload must be namespace/name in a watched namespace");
            var service = monitoring.Services.FirstOrDefault(s => s.Namespace == ns && s.Workload == name)?.Name
                ?? monitoring.Topology.Components.FirstOrDefault(c => c.Workload == name && (c.Namespace is null or "" || c.Namespace == ns))?.Name
                ?? $"{ns}-{name}";
            return (ns, name, service);
        }
        var configured = monitoring.Services.FirstOrDefault(s => s.Name == workload)
            ?? throw new DomainException("metrics.workload",
                $"workload must be namespace/name or a monitored service: {string.Join(", ", monitoring.Services.Select(s => s.Name))}");
        var valid = configured.Namespace is { } n && DnsName().IsMatch(n) && DnsName().IsMatch(configured.Workload ?? "");
        return (valid ? configured.Namespace : null, valid ? configured.Workload : null, configured.Name);
    }

    public async Task<MetricRange> RangeAsync(string? series, string? node, string? workload, int? minutes, CancellationToken ct, EdgeRef? edge = null)
    {
        var query = Query(series, node, workload, edge);
        var span = TimeSpan.FromMinutes(Math.Clamp(minutes ?? DefaultMinutes, 5, MaxMinutes));
        var end = clock.UtcNow;
        var step = TimeSpan.FromSeconds(Math.Max(15, Math.Ceiling(span.TotalSeconds / 240)));
        var data = await metrics.RangeAsync(query, end - span, end, step, ct);
        return new MetricRange(series!, Catalog.First(s => s.Id == series).Unit, end - span, end, (int)step.TotalSeconds, data);
    }
}
