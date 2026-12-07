using System.Text.RegularExpressions;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Common;

namespace ReapOps.Application.Nodes;

public sealed record SeriesDefinition(string Id, string Scope, string Unit, string Template);

public sealed record MetricRange(string Series, string Unit, DateTime Start, DateTime End, int StepSeconds, IReadOnlyList<MetricSeries> Data);

public sealed partial class MetricRanges(IMetricsReader metrics, MonitoringOptions monitoring, IClock clock)
{
    public const int DefaultMinutes = 60;
    public const int MaxMinutes = 7 * 24 * 60;
    const string Fs = """fstype!~"tmpfs|overlay|squashfs" """;

    public static readonly IReadOnlyList<SeriesDefinition> Catalog =
    [
        new("node_cpu", "node", "%", """100 * (1 - avg by (instance) (rate(node_cpu_seconds_total{mode="idle",instance="{node}"}[5m])))"""),
        new("node_memory", "node", "%", """100 * (1 - node_memory_MemAvailable_bytes{instance="{node}"} / node_memory_MemTotal_bytes{instance="{node}"})"""),
        new("node_disk", "node", "%", "100 * (1 - min by (instance) (node_filesystem_avail_bytes{instance=\"{node}\"," + Fs.Trim() + "} / node_filesystem_size_bytes{instance=\"{node}\"," + Fs.Trim() + "}))"),
        new("workload_cpu", "workload", "cores", """sum(rate(container_cpu_usage_seconds_total{namespace="{namespace}",pod=~"{workload}-.*",container!=""}[5m]))"""),
        new("workload_memory", "workload", "bytes", """sum(container_memory_working_set_bytes{namespace="{namespace}",pod=~"{workload}-.*",container!=""})"""),
        new("workload_rps", "workload", "requests/s", """sum(rate(http_server_request_duration_seconds_count{service_name="{service}"}[5m]))"""),
        new("workload_error_ratio", "workload", "ratio", """(sum(rate(http_server_request_duration_seconds_count{service_name="{service}",http_response_status_code=~"5.."}[5m])) or vector(0)) / sum(rate(http_server_request_duration_seconds_count{service_name="{service}"}[5m]))"""),
    ];

    [GeneratedRegex("^[a-z0-9]([-a-z0-9.]{0,251}[a-z0-9])?$")]
    private static partial Regex DnsName();

    public string Query(string? series, string? node, string? workload)
    {
        var definition = Catalog.FirstOrDefault(s => s.Id == series)
            ?? throw new DomainException("metrics.series", $"Unknown series; allowed: {string.Join(", ", Catalog.Select(s => s.Id))}");
        if (definition.Scope == "node")
        {
            if (node is null || !DnsName().IsMatch(node)) throw new DomainException("metrics.node", "node must be a node name");
            return definition.Template.Replace("{node}", node, StringComparison.Ordinal);
        }
        var service = monitoring.Services.FirstOrDefault(s => s.Name == workload)
            ?? throw new DomainException("metrics.workload", $"workload must be a monitored service: {string.Join(", ", monitoring.Services.Select(s => s.Name))}");
        if (definition.Template.Contains("{namespace}", StringComparison.Ordinal)
            && (service.Namespace is not { } ns || !DnsName().IsMatch(ns) || !DnsName().IsMatch(service.Workload ?? "")))
            throw new DomainException("metrics.workload", $"{service.Name} has no namespace and workload configured");
        if (!DnsName().IsMatch(service.Name)) throw new DomainException("metrics.workload", $"{service.Name} is not a valid service name");
        return definition.Template.Replace("{namespace}", service.Namespace ?? "", StringComparison.Ordinal)
            .Replace("{workload}", service.Workload ?? "", StringComparison.Ordinal)
            .Replace("{service}", service.Name, StringComparison.Ordinal);
    }

    public async Task<MetricRange> RangeAsync(string? series, string? node, string? workload, int? minutes, CancellationToken ct)
    {
        var query = Query(series, node, workload);
        var span = TimeSpan.FromMinutes(Math.Clamp(minutes ?? DefaultMinutes, 5, MaxMinutes));
        var end = clock.UtcNow;
        var step = TimeSpan.FromSeconds(Math.Max(15, Math.Ceiling(span.TotalSeconds / 240)));
        var data = await metrics.RangeAsync(query, end - span, end, step, ct);
        return new MetricRange(series!, Catalog.First(s => s.Id == series).Unit, end - span, end, (int)step.TotalSeconds, data);
    }
}
