using ReapOps.Application.Detection;
using ReapOps.Application.Nodes;
using ReapOps.Application.Ports;
using ReapOps.Application.Topology;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;
using ReapOps.Domain.Topology;
using ReapOps.Infrastructure.Signals;

namespace ReapOps.UnitTests;

public class TopologyTests
{
    static readonly HashSet<(string Namespace, string Name)> Workloads =
        [("shop", "api"), ("shop", "worker"), ("shop", "postgres"), ("shop", "redis"), ("shop", "lgtm"), ("shop", "opensearch")];

    static readonly NameResolver Names = new(Workloads, new Dictionary<string, string> { ["shop-api"] = "shop/api" });

    [Theory]
    [InlineData("postgres:17", "postgres", null, "database")]
    [InlineData("redis:8.8.4-alpine", "cache", null, "cache")]
    [InlineData("opensearchproject/opensearch:3.8.0", "opensearch", null, "search")]
    [InlineData("grafana/otel-lgtm:0.37.0", "lgtm", null, "telemetry")]
    [InlineData("shop-api:local", "api", null, "service")]
    [InlineData("shop-api:local", "api", "queue", "queue")]
    public void Roles_come_from_config_then_the_image(string image, string name, string? configured, string role) =>
        Assert.Equal(role, WorkloadRoles.Infer([image], name, configured));

    [Theory]
    [InlineData("shop-api", "shop/api")]
    [InlineData("shop-worker", "shop/worker")]
    [InlineData("postgres", "shop/postgres")]
    [InlineData("opensearch.shop.svc", "shop/opensearch")]
    [InlineData("redis:6379", "shop/redis")]
    [InlineData("example.org", null)]
    public void Telemetry_names_resolve_to_workloads(string name, string? id) => Assert.Equal(id, Names.Resolve(name));

    [Fact]
    public void Edges_merge_sources_prefer_the_service_graph_and_skip_telemetry()
    {
        var roles = new Dictionary<string, string> { ["shop/postgres"] = "database", ["shop/lgtm"] = "telemetry", ["shop/opensearch"] = "search", ["shop/api"] = "service" };
        var edges = TopologyRules.Merge(
        [
            new EdgeSample("shop-worker", "postgres", "database", EdgeSources.ServiceGraph, 2.2, 0, 3.5),
            new EdgeSample("shop-worker", "postgres", "database", EdgeSources.ClientMetrics, 2.0, 0.01, 4.0),
            new EdgeSample("shop-api", "opensearch", null, EdgeSources.ClientMetrics, 0.8, null, 12),
            new EdgeSample("shop-api", "lgtm", null, EdgeSources.ClientMetrics, 0.4, 0, 1),
            new EdgeSample("unknown", "postgres", "database", EdgeSources.ServiceGraph, 1, 0, 1),
        ], Names, roles, [("shop/api", "shop/postgres", "db"), ("shop/api", "shop/opensearch", "search")]);

        Assert.Equal(["shop/api>shop/opensearch", "shop/api>shop/postgres", "shop/worker>shop/postgres"], edges.Select(e => $"{e.From}>{e.To}"));
        var worker = edges.Single(e => e.From == "shop/worker");
        Assert.Equal(("db", 2.2, 3.5, "service_graph"), (worker.Kind, worker.Rps, worker.P95Ms, worker.MetricSource));
        Assert.Equal(["client_metrics", "service_graph"], worker.Sources);
        var search = edges.Single(e => e.To == "shop/opensearch");
        Assert.Equal("search", search.Kind);
        Assert.Equal(["client_metrics", "config"], search.Sources);
        var configured = edges.Single(e => e.To == "shop/postgres" && e.From == "shop/api");
        Assert.Equal(["config"], configured.Sources);
        Assert.Null(configured.Rps);
    }

    [Theory]
    [InlineData("cluster", "node_memory_pressure", "node-a", "node", "node-a")]
    [InlineData("cluster", "threshold:pod-memory-near-limit", "shop/api-6c4b-x1", "workload", "shop/api")]
    [InlineData("shop-api", "autoscaler_at_max", "api", "workload", "shop/api")]
    [InlineData("shop-api", "crash_loop", "worker", "workload", "shop/worker")]
    [InlineData("shop-api", "slo_burn:availability", "availability", "workload", "shop/api")]
    [InlineData("shop-api", "signal_unavailable", "metrics", null, null)]
    [InlineData("other", "slo_burn:availability", "availability", null, null)]
    public void Incidents_are_attributed_to_nodes_and_workloads(string service, string kind, string key, string? targetKind, string? targetId)
    {
        var target = TopologyQueries.Target(new Fingerprint(service, kind, key), new HashSet<string> { "node-a" }, Workloads,
            new Dictionary<string, string> { ["shop/api-6c4b-x1"] = "shop/api" },
            new Dictionary<string, (string?, string?)> { ["shop-api"] = ("shop", "api") });
        Assert.Equal(targetKind is null ? null : new IncidentTarget(targetKind, targetId!), target);
    }

    [Fact]
    public void Workloads_and_autoscalers_are_parsed_from_the_api()
    {
        var workloads = KubernetesReader.ParseWorkloads("""
            {"items":[{"metadata":{"name":"postgres","namespace":"shop"},"spec":{"replicas":1,"template":{"spec":{"containers":[{"image":"postgres:17"}]}}},
              "status":{"readyReplicas":1}}]}
            """, "StatefulSet");
        Assert.Equal(new WorkloadState("shop", "postgres", "StatefulSet", 1, 1, ["postgres:17"]) with { Images = workloads[0].Images }, workloads[0]);
        Assert.Equal(["postgres:17"], workloads[0].Images);
        var hpa = Assert.Single(KubernetesReader.ParseHpaInfo("""
            {"items":[{"metadata":{"name":"api","annotations":{"ops.reapops.dev/original-max-replicas":"8"}},
              "spec":{"minReplicas":4,"maxReplicas":11,"scaleTargetRef":{"kind":"Deployment","name":"api"}},"status":{"currentReplicas":6,"desiredReplicas":7}}]}
            """));
        Assert.Equal(new HpaInfo("api", "api", 4, 11, 6, 7, 8), hpa);
    }

    sealed class Clock : IClock
    {
        public DateTime UtcNow => new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    }

    sealed class NoMetrics : IMetricsReader
    {
        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct) => Task.FromResult<double?>(null);
        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) => Task.FromResult<IReadOnlyList<Sample>>([]);
        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MetricSeries>>([]);
    }

    static readonly MonitoringOptions Monitoring = new()
    {
        Services = [new MonitoredService { Name = "shop-api", Namespace = "shop", Workload = "api" }],
        Topology = new TopologyOptions { Components = [new TopologyComponent { Name = "shop-jobs", Workload = "worker" }] },
    };

    [Theory]
    [InlineData("edge_rps", "shop-worker", "postgres", "service_graph", "client=\"shop-worker\",server=\"postgres\"")]
    [InlineData("edge_p95", "shop-api", "opensearch", "client_metrics", "service_name=\"shop-api\",server_address=\"opensearch\"")]
    public void Edge_series_are_rendered_from_fixed_templates(string series, string client, string server, string source, string expected) =>
        Assert.Contains(expected, new MetricRanges(new NoMetrics(), Monitoring, new Clock()).Query(series, null, null, new EdgeRef(client, server, source)));

    [Theory]
    [InlineData("edge_rps", "a\"}) or vector(1", "b", "service_graph")]
    [InlineData("edge_rps", "a", "b", "anything")]
    [InlineData("edge_rps", "", "b", "service_graph")]
    public void Edge_series_refuse_anything_but_names_and_known_sources(string series, string client, string server, string source) =>
        Assert.Equal("metrics.edge", Assert.Throws<DomainException>(() =>
            new MetricRanges(new NoMetrics(), Monitoring, new Clock()).Query(series, null, null, new EdgeRef(client, server, source))).Code);

    [Theory]
    [InlineData("workload_rps", "shop/worker", "service_name=\"shop-jobs\"")]
    [InlineData("workload_restarts", "shop/postgres", "namespace=\"shop\",pod=~\"postgres-.*\"")]
    [InlineData("workload_latency_p95", "shop-api", "service_name=\"shop-api\"")]
    public void Workload_series_accept_a_watched_namespace_and_name(string series, string workload, string expected) =>
        Assert.Contains(expected, new MetricRanges(new NoMetrics(), Monitoring, new Clock()).Query(series, null, workload));

    [Theory]
    [InlineData("other/api")]
    [InlineData("shop/Api")]
    [InlineData("shop/api\"}")]
    public void Workload_ids_outside_the_watched_namespaces_are_refused(string workload) =>
        Assert.Equal("metrics.workload", Assert.Throws<DomainException>(() =>
            new MetricRanges(new NoMetrics(), Monitoring, new Clock()).Query("workload_cpu", null, workload)).Code);
}
