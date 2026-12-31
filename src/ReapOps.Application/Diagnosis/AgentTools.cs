using System.Globalization;
using System.Text;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;

namespace ReapOps.Application.Diagnosis;

public static partial class ToolOutput
{
    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)<\s*/?\s*tool_output[^>\n]*>?")]
    private static partial System.Text.RegularExpressions.Regex Tag();

    public const int MaxLength = 4000;

    public const int MaxTraceLength = 2000;

    public static ToolTrace Trace(ToolCall call, string content, bool isError)
    {
        var text = Domain.Agent.Redactor.Redact(content);
        if (text.Length > MaxTraceLength) text = text[..MaxTraceLength] + " [truncated]";
        var arguments = call.Arguments.ToDictionary(a => a.Key, a => Domain.Agent.Redactor.Redact(a.Value), StringComparer.Ordinal);
        return new ToolTrace(call.Id, call.Name, arguments, text, isError);
    }

    public static string Untrusted(string tool, string callId, string content)
    {
        var text = Domain.Agent.Redactor.Redact(content);
        if (text.Length > MaxLength) text = text[..MaxLength] + "\n[truncated]";
        text = Tag().Replace(text, "[tag]");
        return $"<tool_output tool=\"{tool}\" call_id=\"{callId}\">\n{text}\n</tool_output>";
    }

    public static string Arg(IReadOnlyDictionary<string, string> args, string name) =>
        args.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : throw new ArgumentException($"Missing argument '{name}'");
}

public sealed class QueryMetricsTool(IMetricsReader metrics, IClock clock) : IAgentTool
{
    public const int MaxSeries = 30;

    static string Number(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("query_metrics",
        "Evaluate a PromQL expression now or a number of minutes ago. One result is a plain number; with by (label) every series is listed with its labels, highest first. Use it to compare error rates, latency, traffic and saturation before and during the incident, and to see which route, status or pod is affected.",
        [
            new ToolParameter("query", "PromQL expression, for example sum(rate(http_server_request_duration_seconds_count[5m])) or sum by (http_route) (rate(http_server_request_duration_seconds_count[5m]))"),
            new ToolParameter("minutes_ago", "Optional: evaluate the expression this many minutes in the past", Required: false),
        ]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var query = ToolOutput.Arg(arguments, "query");
        DateTime? at = arguments.TryGetValue("minutes_ago", out var m) && int.TryParse(m, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? clock.UtcNow.AddMinutes(-Math.Min(minutes, 60 * 24 * 8)) : null;
        var samples = await metrics.VectorAsync(query, at, ct);
        if (samples.Count == 0) return "no data";
        if (samples is [{ Labels.Count: 0 } single]) return Number(single.Value);
        var lines = samples.OrderByDescending(s => s.Value).Take(MaxSeries)
            .Select(s => $"{{{string.Join(", ", s.Labels.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key}=\"{l.Value}\""))}}} {Number(s.Value)}");
        return string.Join('\n', lines) + (samples.Count > MaxSeries ? $"\n... {samples.Count - MaxSeries} more series; aggregate or filter" : "");
    }
}

public sealed class ListMetricsTool(IMetricsReader metrics) : IAgentTool
{
    public const int MaxNames = 150;

    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("list_metrics",
        "List the metric names that exist in Prometheus, optionally only those containing a word. Use it before writing a query so that you query metrics that exist.",
        [new ToolParameter("contains", "Optional word that the metric name must contain, for example http, orders, memory or db", Required: false)]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var names = await metrics.MetricNamesAsync(ct);
        if (arguments.TryGetValue("contains", out var word) && !string.IsNullOrWhiteSpace(word))
            names = names.Where(n => n.Contains(word.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var shown = names.Take(MaxNames).ToList();
        return shown.Count == 0 ? "no metrics" : string.Join("\n", shown) + (names.Count > shown.Count ? $"\n... {names.Count - shown.Count} more; narrow with contains" : "");
    }
}

public sealed class WorkloadStatusTool(IClusterReader cluster, MonitoringOptions monitoring) : IAgentTool
{
    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("workload_status",
        "List the autoscalers and pod states (waiting reason, last termination reason, restarts) of a watched namespace.",
        [new ToolParameter("namespace", "A namespace that ReapOps watches")]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var ns = ToolOutput.Arg(arguments, "namespace");
        if (!monitoring.Services.Any(s => s.Namespace == ns)) return $"Namespace '{ns}' is not watched; allowed: {string.Join(", ", monitoring.Services.Select(s => s.Namespace).OfType<string>().Distinct())}";
        var snapshot = await cluster.SnapshotAsync(ns, ct);
        var sb = new StringBuilder();
        foreach (var h in snapshot.Autoscalers) sb.AppendLine(CultureInfo.InvariantCulture, $"autoscaler {h.Name}: {h.Current} replicas (min {h.Min}, max {h.Max}, desired {h.Desired})");
        foreach (var p in snapshot.Pods)
            sb.AppendLine(CultureInfo.InvariantCulture, $"pod {p.Name} ({p.Workload}): restarts {p.Restarts}, waiting {p.WaitingReason ?? "-"}, last exit {p.LastTerminationReason ?? "-"} at {p.LastTerminatedAt?.ToString("u", CultureInfo.InvariantCulture) ?? "-"}");
        return sb.Length == 0 ? "no workloads" : sb.ToString();
    }
}

public sealed class NodeStatusTool(Nodes.NodeQueries nodes) : IAgentTool
{
    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("node_status",
        "Show the cluster nodes: conditions (Ready, MemoryPressure, DiskPressure, PIDPressure), capacity and allocatable, the sum of pod requests, CPU, memory and disk usage when node metrics exist, kubelet version, OS and kernel, taints, the pods of the watched namespaces on each node, and pods still waiting for a node. Use it to tell whether the nodes have room for more replicas.",
        [new ToolParameter("node", "Optional: only this node", Required: false)]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var only = arguments.TryGetValue("node", out var n) && !string.IsNullOrWhiteSpace(n) ? n.Trim() : null;
        return Nodes.NodeQueries.Render(await nodes.StatusAsync(ct), only);
    }
}

public sealed class RecentDeploysTool(IRolloutReader rollouts, MonitoringOptions monitoring, IClock clock) : IAgentTool
{
    public const int DefaultHours = 24;
    public const int MaxHours = 168;
    public const int PerWorkload = 5;

    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("recent_deploys",
        "List the recent rollouts of the deployments in a watched namespace, newest first: revision, when, container images (with the previous image when it changed), restarts requested and ready replicas. Use it to answer what changed before the incident.",
        [
            new ToolParameter("namespace", "A namespace that ReapOps watches"),
            new ToolParameter("workload", "Optional: only deployments whose name contains this text", Required: false),
            new ToolParameter("hours", $"Optional: how far back to look, default {DefaultHours}, at most {MaxHours}", Required: false),
        ]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var ns = ToolOutput.Arg(arguments, "namespace");
        if (!monitoring.Services.Any(s => s.Namespace == ns)) return $"Namespace '{ns}' is not watched; allowed: {string.Join(", ", monitoring.Services.Select(s => s.Namespace).OfType<string>().Distinct())}";
        var hours = arguments.TryGetValue("hours", out var h) && int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? Math.Min(n, MaxHours) : DefaultHours;
        var workload = arguments.TryGetValue("workload", out var w) && !string.IsNullOrWhiteSpace(w) ? w.Trim() : null;
        return Render(await rollouts.RolloutsAsync(ns, ct), workload, hours, clock.UtcNow);
    }

    public static string Render(IReadOnlyList<Rollout> all, string? workload, int hours, DateTime now)
    {
        var since = now.AddHours(-hours);
        var sb = new StringBuilder();
        var groups = all.Where(r => workload is null || r.Workload.Contains(workload, StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.Workload, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var ordered = group.OrderByDescending(r => r.Revision).ToList();
            var lines = new List<string>();
            for (var i = 0; i < ordered.Count && lines.Count < PerWorkload; i++)
            {
                var r = ordered[i];
                var newerOlder = ordered.Skip(i + 1).Where(o => o.CreatedAt > r.CreatedAt).Select(o => (DateTime?)o.CreatedAt).Max();
                var at = newerOlder ?? r.CreatedAt;
                if (at < since) break;
                var when = newerOlder is { } after
                    ? $"after {Stamp(after)} ({Ago(now - after)}; rollback to an existing ReplicaSet, exact time unknown)"
                    : $"at {Stamp(r.CreatedAt)} ({Ago(now - r.CreatedAt)})";
                var previous = i + 1 < ordered.Count ? ordered[i + 1] : null;
                lines.Add($"  revision {r.Revision.ToString(CultureInfo.InvariantCulture)} {when}: {Images(r, previous)}; {r.ReadyReplicas.ToString(CultureInfo.InvariantCulture)}/{r.Replicas.ToString(CultureInfo.InvariantCulture)} ready"
                    + (r.RestartedAt is { } restart ? $"; restart requested {Stamp(restart)}" : "")
                    + (string.IsNullOrWhiteSpace(r.ChangeCause) ? "" : $"; change cause: {r.ChangeCause}"));
            }
            if (lines.Count == 0)
            {
                var current = ordered[0];
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"deployment {group.Key}: no rollout in the last {hours} h; current revision {current.Revision} since {Stamp(current.CreatedAt)} ({Ago(now - current.CreatedAt)}), image {string.Join(", ", current.Images)}");
                continue;
            }
            sb.AppendLine(CultureInfo.InvariantCulture, $"deployment {group.Key}:");
            foreach (var line in lines) sb.AppendLine(line);
        }
        return sb.Length == 0 ? (workload is null ? "no deployments" : $"no deployment matches '{workload}'") : sb.ToString().TrimEnd();
    }

    static string Images(Rollout r, Rollout? previous)
    {
        var images = string.Join(", ", r.Images);
        if (previous is null) return $"image {images} (first revision kept)";
        return r.Images.SequenceEqual(previous.Images) ? $"image {images} (unchanged)" : $"image {images} (was {string.Join(", ", previous.Images)})";
    }

    static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z";

    static string Ago(TimeSpan d) => d.TotalMinutes < 120 ? $"{Math.Max(0, (int)d.TotalMinutes)} min ago"
        : d.TotalHours < 48 ? $"{(int)d.TotalHours} h ago" : $"{(int)d.TotalDays} d ago";
}

public sealed class IncidentHistoryTool(IIncidentReader incidents) : IAgentTool
{
    public ToolSpec Spec => Definition;

    public static readonly ToolSpec Definition = new("incident_history",
        "List the recent incidents of a service, including resolved ones, to see whether this has happened before.",
        [new ToolParameter("service", "Service name as shown in the incident")]);

    public async Task<string> ExecuteAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken ct)
    {
        var service = ToolOutput.Arg(arguments, "service");
        var rows = (await incidents.ListAsync(null, 200, ct)).Where(i => i.Service == service).Take(20).ToList();
        return rows.Count == 0 ? "no incidents" : string.Join("\n", rows.Select(i =>
            $"{i.OpenedAt.ToString("u", CultureInfo.InvariantCulture)} {i.Severity} {i.Status}: {i.Title}"));
    }
}
