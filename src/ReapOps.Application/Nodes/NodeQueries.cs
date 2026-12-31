using System.Globalization;
using System.Text;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Nodes;

namespace ReapOps.Application.Nodes;

public interface INodeReader
{
    Task<IReadOnlyList<NodeState>> NodesAsync(CancellationToken ct);
    Task<IReadOnlyList<PodPlacement>> PlacementsAsync(string @namespace, CancellationToken ct);
}

public sealed record NodeUsage(double? CpuPercent, double? MemoryPercent, double? DiskPercent);

public sealed record NodeStatus(NodeState Node, Resources Requested, bool RequestsFromMetrics, NodeUsage Usage, IReadOnlyList<PodPlacement> Pods);

public sealed record NodeReport(IReadOnlyList<NodeStatus> Nodes, IReadOnlyList<PodPlacement> Unscheduled);

public sealed class NodeQueries(INodeReader nodes, IMetricsReader metrics, MonitoringOptions monitoring)
{
    public const string RequestsQuery = """
        sum by (node, resource) (kube_pod_container_resource_requests{resource=~"cpu|memory"}
          * on (namespace, pod) group_left () max by (namespace, pod) (kube_pod_status_phase{phase=~"Pending|Running"}))
        """;
    public const string CpuQuery = """100 * (1 - avg by (instance) (rate(node_cpu_seconds_total{mode="idle"}[5m])))""";
    public const string MemoryQuery = "100 * (1 - node_memory_MemAvailable_bytes / node_memory_MemTotal_bytes)";
    public const string DiskQuery = """
        100 * (1 - min by (instance) (node_filesystem_avail_bytes{fstype!~"tmpfs|overlay|squashfs"} / node_filesystem_size_bytes{fstype!~"tmpfs|overlay|squashfs"}))
        """;

    public IReadOnlyList<string> Namespaces => monitoring.Services.Select(s => s.Namespace).OfType<string>().Where(n => n.Length > 0)
        .Distinct(StringComparer.Ordinal).ToList();

    public async Task<NodeReport> StatusAsync(CancellationToken ct, IEnumerable<string>? extraNamespaces = null)
    {
        var list = await nodes.NodesAsync(ct);
        var placements = new List<PodPlacement>();
        foreach (var ns in Namespaces.Concat(extraNamespaces ?? []).Distinct(StringComparer.Ordinal))
            placements.AddRange(await nodes.PlacementsAsync(ns, ct));
        var requested = await RequestedFromMetricsAsync(ct);
        var cpu = await ByInstanceAsync(CpuQuery, ct);
        var memory = await ByInstanceAsync(MemoryQuery, ct);
        var disk = await ByInstanceAsync(DiskQuery, ct);
        var statuses = list.Select(n =>
        {
            var pods = placements.Where(p => p.Node == n.Name).OrderBy(p => p.Namespace, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
            var fromMetrics = requested?.TryGetValue(n.Name, out var r) == true;
            var sum = fromMetrics ? requested![n.Name]
                : pods.Where(p => p.Phase is "Pending" or "Running").Aggregate(Resources.Zero, (acc, p) => acc + p.Requests);
            return new NodeStatus(n, sum, fromMetrics, new NodeUsage(cpu?.GetValueOrDefault(n.Name), memory?.GetValueOrDefault(n.Name), disk?.GetValueOrDefault(n.Name)), pods);
        }).ToList();
        return new NodeReport(statuses, placements.Where(p => p.Node is null && p.Phase == "Pending").ToList());
    }

    async Task<Dictionary<string, Resources>?> RequestedFromMetricsAsync(CancellationToken ct)
    {
        try
        {
            var samples = await metrics.VectorAsync(RequestsQuery, null, ct);
            if (samples.Count == 0) return null;
            var byNode = new Dictionary<string, Resources>(StringComparer.Ordinal);
            foreach (var s in samples)
            {
                if (s.Labels.GetValueOrDefault("node") is not { Length: > 0 } node) continue;
                var current = byNode.GetValueOrDefault(node, Resources.Zero);
                byNode[node] = s.Labels.GetValueOrDefault("resource") == "cpu"
                    ? current with { CpuMillis = (long)Math.Round(s.Value * 1000) }
                    : current with { MemoryBytes = (long)Math.Round(s.Value) };
            }
            return byNode;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    async Task<Dictionary<string, double>?> ByInstanceAsync(string query, CancellationToken ct)
    {
        try
        {
            return (await metrics.VectorAsync(query, null, ct)).Where(s => s.Labels.ContainsKey("instance"))
                .GroupBy(s => s.Labels["instance"]).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    public static string Render(NodeReport report, string? only = null)
    {
        var sb = new StringBuilder();
        foreach (var s in report.Nodes.Where(s => only is null || s.Node.Name == only))
        {
            var n = s.Node;
            sb.AppendLine(CultureInfo.InvariantCulture, $"node {n.Name}: {(n.IsReady ? "Ready" : "NotReady")}{(n.Unschedulable ? ", cordoned" : "")}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  conditions: {string.Join(", ", n.Conditions.Select(c => $"{c.Key}={c.Value}"))}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  capacity: cpu {Quantity.FormatCpu(n.Capacity.CpuMillis)}, memory {Quantity.FormatBytes(n.Capacity.MemoryBytes)}; allocatable: cpu {Quantity.FormatCpu(n.Allocatable.CpuMillis)}, memory {Quantity.FormatBytes(n.Allocatable.MemoryBytes)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  requested by pods: cpu {Quantity.FormatCpu(s.Requested.CpuMillis)} ({Pct(s.Requested.CpuMillis, n.Allocatable.CpuMillis)}), memory {Quantity.FormatBytes(s.Requested.MemoryBytes)} ({Pct(s.Requested.MemoryBytes, n.Allocatable.MemoryBytes)}){(s.RequestsFromMetrics ? " across all namespaces" : " in the watched namespaces only")}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  usage: cpu {Usage(s.Usage.CpuPercent)}, memory {Usage(s.Usage.MemoryPercent)}, disk {Usage(s.Usage.DiskPercent)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  kubelet {n.KubeletVersion}, os {n.OsImage}, kernel {n.KernelVersion}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  taints: {(n.Taints.Count == 0 ? "none" : string.Join(", ", n.Taints))}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"  pods in watched namespaces ({s.Pods.Count}):");
            foreach (var p in s.Pods)
                sb.AppendLine(CultureInfo.InvariantCulture, $"    {p.Namespace}/{p.Name} ({p.Workload}): {p.Phase}{(p.Reason is null ? "" : $" ({p.Reason})")}, requests cpu {Quantity.FormatCpu(p.Requests.CpuMillis)}, memory {Quantity.FormatBytes(p.Requests.MemoryBytes)}");
        }
        if (only is null && report.Unscheduled.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"pods waiting for a node ({report.Unscheduled.Count}):");
            foreach (var p in report.Unscheduled)
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {p.Namespace}/{p.Name} ({p.Workload}): Pending{(p.Reason is null ? "" : $" ({p.Reason})")}, requests cpu {Quantity.FormatCpu(p.Requests.CpuMillis)}, memory {Quantity.FormatBytes(p.Requests.MemoryBytes)}");
        }
        return sb.Length == 0 ? (only is null ? "no nodes" : $"no node named '{only}'") : sb.ToString().TrimEnd();
    }

    static string Pct(long part, long whole) => whole > 0 ? (100.0 * part / whole).ToString("0", CultureInfo.InvariantCulture) + "% of allocatable" : "-";

    static string Usage(double? v) => v is { } x ? x.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "unknown (no node metrics)";
}
