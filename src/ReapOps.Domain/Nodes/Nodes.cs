using System.Globalization;
using ReapOps.Domain.Incidents;

namespace ReapOps.Domain.Nodes;

public sealed record Resources(long CpuMillis, long MemoryBytes)
{
    public static readonly Resources Zero = new(0, 0);
    public static Resources operator +(Resources a, Resources b) => new(a.CpuMillis + b.CpuMillis, a.MemoryBytes + b.MemoryBytes);
    public static Resources operator -(Resources a, Resources b) => new(a.CpuMillis - b.CpuMillis, a.MemoryBytes - b.MemoryBytes);
}

public sealed record NodeState(string Name, IReadOnlyDictionary<string, string> Conditions, Resources Capacity, Resources Allocatable,
    string KubeletVersion, string OsImage, string KernelVersion, IReadOnlyList<string> Taints, bool Unschedulable)
{
    public bool IsReady => Conditions.TryGetValue("Ready", out var s) && s == "True";

    public bool AcceptsPods => IsReady && !Unschedulable && !Taints.Any(t => t.EndsWith(":NoSchedule", StringComparison.Ordinal) || t.EndsWith(":NoExecute", StringComparison.Ordinal));
}

public sealed record PodPlacement(string Namespace, string Name, string Workload, string? Node, string Phase, Resources Requests, string? Reason);

public static class Quantity
{
    public static long CpuMillis(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var v = value.Trim();
        if (v.EndsWith('m')) return long.TryParse(v[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;
        if (v.EndsWith('u')) return double.TryParse(v[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var u) ? (long)Math.Ceiling(u / 1000) : 0;
        if (v.EndsWith('n')) return double.TryParse(v[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (long)Math.Ceiling(n / 1_000_000) : 0;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var cores) ? (long)Math.Round(cores * 1000) : 0;
    }

    static readonly (string Suffix, double Factor)[] Units =
    [
        ("Ki", 1024d), ("Mi", 1024d * 1024), ("Gi", 1024d * 1024 * 1024), ("Ti", 1024d * 1024 * 1024 * 1024),
        ("k", 1e3), ("M", 1e6), ("G", 1e9), ("T", 1e12), ("m", 1e-3),
    ];

    public static long Bytes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var v = value.Trim();
        foreach (var (suffix, factor) in Units)
            if (v.EndsWith(suffix, StringComparison.Ordinal))
                return double.TryParse(v[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (long)Math.Round(n * factor) : 0;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? (long)Math.Round(b) : 0;
    }

    public static string FormatCpu(long millis) => millis % 1000 == 0 ? (millis / 1000).ToString(CultureInfo.InvariantCulture) : $"{millis.ToString(CultureInfo.InvariantCulture)}m";

    public static string FormatBytes(long bytes) => Math.Abs(bytes) >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.##", CultureInfo.InvariantCulture) + "Gi"
        : (bytes / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture) + "Mi";
}

public static class NodeRules
{
    public const string Service = "cluster";

    public static readonly IReadOnlyList<(string Condition, string Kind, Severity Severity, string Problem)> Watched =
    [
        ("Ready", "node_not_ready", Severity.Critical, "is not ready"),
        ("MemoryPressure", "node_memory_pressure", Severity.Critical, "is under memory pressure"),
        ("DiskPressure", "node_disk_pressure", Severity.Critical, "is under disk pressure"),
        ("PIDPressure", "node_pid_pressure", Severity.Warning, "is running out of process IDs"),
    ];

    public static IReadOnlyList<Condition> Evaluate(IReadOnlyList<NodeState> nodes)
    {
        var conditions = new List<Condition>();
        foreach (var node in nodes)
            foreach (var (type, kind, severity, problem) in Watched)
            {
                var status = node.Conditions.GetValueOrDefault(type, "Unknown");
                var bad = type == "Ready" ? status != "True" : status == "True";
                if (!bad) continue;
                conditions.Add(new Condition(new Fingerprint(Service, kind, node.Name), severity, $"Node {node.Name} {problem}",
                [
                    new Evidence("Condition", $"{type}={status}"),
                    new Evidence("Allocatable", $"cpu {Quantity.FormatCpu(node.Allocatable.CpuMillis)}, memory {Quantity.FormatBytes(node.Allocatable.MemoryBytes)}"),
                    new Evidence("Other conditions", string.Join(", ", node.Conditions.Where(c => c.Key != type).Select(c => $"{c.Key}={c.Value}"))),
                ]));
            }
        return conditions;
    }
}

public sealed record NodeRoomResult(bool Fits, int Fit, int Needed, string Detail);

public static class NodeRoom
{
    public static NodeRoomResult Check(IReadOnlyList<(NodeState Node, Resources Requested)> nodes, Resources perPod, int extraReplicas)
    {
        if (extraReplicas <= 0) return new(true, 0, 0, "no extra replicas are needed");
        var fit = 0;
        var parts = new List<string>();
        foreach (var (node, requested) in nodes)
        {
            var free = node.Allocatable - requested;
            var count = !node.AcceptsPods ? 0 : (int)Math.Max(0, Math.Min(
                perPod.CpuMillis > 0 ? free.CpuMillis / perPod.CpuMillis : int.MaxValue,
                perPod.MemoryBytes > 0 ? free.MemoryBytes / perPod.MemoryBytes : int.MaxValue));
            count = Math.Min(count, 10_000);
            fit += count;
            parts.Add(node.AcceptsPods
                ? $"{node.Name}: free cpu {Quantity.FormatCpu(free.CpuMillis)} of {Quantity.FormatCpu(node.Allocatable.CpuMillis)}, memory {Quantity.FormatBytes(free.MemoryBytes)} of {Quantity.FormatBytes(node.Allocatable.MemoryBytes)} -> {count} pods"
                : $"{node.Name}: not schedulable");
        }
        var detail = $"{extraReplicas} extra replicas x (cpu {Quantity.FormatCpu(perPod.CpuMillis)}, memory {Quantity.FormatBytes(perPod.MemoryBytes)}) need room for {extraReplicas} pods; the nodes fit {fit}. {string.Join("; ", parts)}";
        return new(fit >= extraReplicas, fit, extraReplicas, detail);
    }
}
