using System.Text.RegularExpressions;
using ReapOps.Application.Approvals;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;
using ReapOps.Domain.Nodes;

namespace ReapOps.Application.Topology;

public sealed record SloStatus(string Service, string Slo, double Objective, double? BudgetRemaining, double? Burn1h);

public sealed record DeployMark(string Workload, int Revision, DateTime At, IReadOnlyList<string> Images, string? ChangeCause);

public sealed record ProposalBrief(Guid Id, Guid IncidentId, string ActionId, string Status, DateTime CreatedAt, IReadOnlyDictionary<string, string> Parameters);

public sealed record WorkloadDetail(string Id, string? Service, IReadOnlyList<SloStatus> Slos, IReadOnlyList<DeployMark> Deploys,
    IReadOnlyList<ProposalBrief> Proposals);

public sealed record IncidentChart(string Title, string? Unit, DateTime Start, DateTime End, int StepSeconds, IReadOnlyList<MetricSeries> Series,
    IReadOnlyList<DeployMark> Deploys);

public sealed partial class ConsoleQueries(IMetricsReader metrics, IRolloutReader rollouts, IIncidentReader incidents, IProposalReader proposals,
    MonitoringOptions monitoring, IClock clock)
{
    public static readonly TimeSpan BudgetWindow = TimeSpan.FromDays(30);
    public static readonly TimeSpan MaxChartSpan = TimeSpan.FromHours(24);

    [GeneratedRegex("^[a-z0-9]([-a-z0-9.]{0,251}[a-z0-9])?$")]
    private static partial Regex DnsName();

    public async Task<IReadOnlyList<SloStatus>> SlosAsync(string? onlyService, CancellationToken ct)
    {
        var list = new List<SloStatus>();
        foreach (var s in monitoring.Services.Where(s => onlyService is null || s.Name == onlyService))
            foreach (var slo in s.Slos)
            {
                var budget = 1 - slo.Objective;
                var month = await TryScalarAsync(PromWindow.Render(slo.ErrorRatioQuery, BudgetWindow), ct);
                var hour = await TryScalarAsync(PromWindow.Render(slo.ErrorRatioQuery, TimeSpan.FromHours(1)), ct);
                list.Add(new SloStatus(s.Name, slo.Name, slo.Objective, month is { } m && budget > 0 ? Math.Round(Math.Max(-1, 1 - m / budget), 4) : null,
                    hour is { } h && budget > 0 ? Math.Round(h / budget, 2) : null));
            }
        return list;
    }

    async Task<double?> TryScalarAsync(string query, CancellationToken ct)
    {
        try
        {
            return await metrics.ScalarAsync(query, null, ct) is { } v && double.IsFinite(v) ? v : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<WorkloadDetail> WorkloadAsync(string @namespace, string name, CancellationToken ct)
    {
        var watched = monitoring.Services.Select(s => s.Namespace).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (!watched.Contains(@namespace)) throw new DomainException("workload.namespace", "namespace is not watched");
        if (!DnsName().IsMatch(name)) throw new DomainException("workload.name", "name must be a workload name");
        var service = monitoring.Services.FirstOrDefault(s => s.Namespace == @namespace && s.Workload == name)?.Name;
        var slos = service is null ? [] : await SlosAsync(service, ct);
        var deploys = (await rollouts.RolloutsAsync(@namespace, ct)).Where(r => r.Workload == name)
            .OrderByDescending(r => r.Revision).Take(5).Select(Mark).ToList();
        var pending = (await proposals.PendingAsync(ct))
            .Where(p => p.Parameters.TryGetValue("workload", out var w) && (w == name || w == $"{@namespace}/{name}"))
            .Select(Brief).ToList();
        return new WorkloadDetail($"{@namespace}/{name}", service, slos, deploys, pending);
    }

    static DeployMark Mark(Rollout r) => new(r.Workload, r.Revision, r.RestartedAt is { } at && at > r.CreatedAt ? at : r.CreatedAt, r.Images, r.ChangeCause);

    static ProposalBrief Brief(Proposal p) =>
        new(p.Id, p.IncidentId, p.ActionId, p.Status.ToString().ToLowerInvariant(), p.CreatedAt, p.Parameters);

    public async Task<IncidentChart?> ChartAsync(Guid id, CancellationToken ct)
    {
        if (await incidents.GetAsync(id, ct) is not { } incident) return null;
        var end = incident.ResolvedAt is { } r ? r.AddMinutes(15) : clock.UtcNow;
        if (end > clock.UtcNow) end = clock.UtcNow;
        var start = incident.OpenedAt.AddMinutes(-30);
        if (end - start > MaxChartSpan) start = end - MaxChartSpan;
        var step = TimeSpan.FromSeconds(Math.Max(15, Math.Ceiling((end - start).TotalSeconds / 240)));
        var service = monitoring.Services.FirstOrDefault(s => s.Name == incident.Fingerprint.Service);
        var main = MainQuery(incident.Fingerprint, service);
        IReadOnlyList<MetricSeries> series = [];
        if (main is { } m)
        {
            try
            {
                series = await metrics.RangeAsync(m.Query, start, end, step, ct);
                if (m.Keys is { Count: > 0 } keys)
                    series = series.Where(s => string.Join('/', keys.Select(k => s.Labels.GetValueOrDefault(k, ""))) == incident.Fingerprint.Key).ToList();
                series = series.Take(10).ToList();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                series = [];
            }
        }
        var title = main?.Title ?? "No chart for this kind of incident";
        var unit = main?.Unit;
        if (series.Count == 0 && service is { Namespace: { Length: > 0 } wns, Workload: { Length: > 0 } wl } && DnsName().IsMatch(wns) && DnsName().IsMatch(wl))
        {
            try
            {
                series = await metrics.RangeAsync(
                    $"sum(rate(container_cpu_usage_seconds_total{{namespace=\"{wns}\",pod=~\"{wl}-.*\",container!=\"\"}}[5m]))", start, end, step, ct);
                if (series.Count > 0)
                {
                    title = $"{title}: no data, showing {wl} CPU instead";
                    unit = "cores";
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                series = [];
            }
        }
        var deploys = new List<DeployMark>();
        if (service is { Namespace: { Length: > 0 } ns })
        {
            try
            {
                deploys = (await rollouts.RolloutsAsync(ns, ct)).Select(Mark).Where(d => d.At >= start && d.At <= end).OrderBy(d => d.At).ToList();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                deploys = [];
            }
        }
        return new IncidentChart(title, unit, start, end, (int)step.TotalSeconds, series, deploys);
    }

    public sealed record MainSeries(string Title, string? Unit, string Query, IReadOnlyList<string>? Keys);

    public MainSeries? MainQuery(Fingerprint f, MonitoredService? service)
    {
        var kind = f.Kind;
        if (kind.StartsWith("slo_burn:", StringComparison.Ordinal) && service?.Slos.FirstOrDefault(s => $"slo_burn:{s.Name}" == kind) is { } slo)
            return new($"{service.Name} {slo.Name}: error ratio over 5 minutes", "ratio", PromWindow.Render(slo.ErrorRatioQuery, TimeSpan.FromMinutes(5)), null);
        if (kind.StartsWith("anomaly:", StringComparison.Ordinal) && service?.Anomalies.FirstOrDefault(a => $"anomaly:{a.Name}" == kind) is { } anomaly)
            return new($"{service.Name} {anomaly.Name}", null, anomaly.Query, null);
        if (kind.StartsWith("threshold:", StringComparison.Ordinal))
        {
            var rules = (service?.Thresholds ?? []).Concat(f.Service == NodeRules.Service ? monitoring.Cluster.Thresholds : []);
            if (rules.FirstOrDefault(t => $"threshold:{t.Name}" == kind) is { } t)
            {
                var rule = t.Rule();
                return new($"{t.Name} on {f.Key}", t.Unit, t.Query, rule.LabelKeys);
            }
        }
        if (f.Service == NodeRules.Service && kind.StartsWith("node_", StringComparison.Ordinal) && DnsName().IsMatch(f.Key))
            return new($"Node {f.Key}: memory used", "%",
                $"100 * (1 - node_memory_MemAvailable_bytes{{instance=\"{f.Key}\"}} / node_memory_MemTotal_bytes{{instance=\"{f.Key}\"}})", null);
        if (service?.Namespace is not { Length: > 0 } ns || !DnsName().IsMatch(f.Key) || !DnsName().IsMatch(ns)) return null;
        return kind switch
        {
            "autoscaler_at_max" => new($"{f.Key}: replicas and ceiling", "replicas",
                $"label_replace(sum(kube_horizontalpodautoscaler_status_current_replicas{{namespace=\"{ns}\",horizontalpodautoscaler=\"{f.Key}\"}}), \"series\", \"current\", \"\", \"\")"
                + $" or label_replace(sum(kube_horizontalpodautoscaler_spec_max_replicas{{namespace=\"{ns}\",horizontalpodautoscaler=\"{f.Key}\"}}), \"series\", \"max\", \"\", \"\")", null),
            "crash_loop" or "oom_killed" or "restarts" => new($"{f.Key}: container restarts per 5 minutes", "restarts",
                $"sum(increase(kube_pod_container_status_restarts_total{{namespace=\"{ns}\",pod=~\"{f.Key}-.*\"}}[5m]))", null),
            _ => null,
        };
    }
}
