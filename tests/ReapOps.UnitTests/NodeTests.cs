using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.Nodes;
using ReapOps.Application.Ports;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;
using ReapOps.Domain.Nodes;
using ReapOps.Infrastructure.Capacity;
using ReapOps.Infrastructure.Signals;

namespace ReapOps.UnitTests;

public class NodeTests
{
    static NodeState Node(string name, long cpu = 4000, long memMi = 8192, bool ready = true, bool memoryPressure = false, params string[] taints) =>
        new(name, new Dictionary<string, string> { ["Ready"] = ready ? "True" : "False", ["MemoryPressure"] = memoryPressure ? "True" : "False" },
            new(cpu, memMi << 20), new(cpu, memMi << 20), "v1.35.5", "K3s", "6.18", taints, false);

    [Theory]
    [InlineData("250m", 250)]
    [InlineData("2", 2000)]
    [InlineData("0.5", 500)]
    [InlineData("1500000n", 2)]
    public void Cpu_quantities_are_read_in_millicores(string text, long millis) => Assert.Equal(millis, Quantity.CpuMillis(text));

    [Theory]
    [InlineData("64Mi", 64L << 20)]
    [InlineData("1Gi", 1L << 30)]
    [InlineData("1G", 1_000_000_000L)]
    [InlineData("128974848", 128974848L)]
    [InlineData("500k", 500_000L)]
    public void Memory_quantities_are_read_in_bytes(string text, long bytes) => Assert.Equal(bytes, Quantity.Bytes(text));

    [Fact]
    public void Node_room_counts_whole_pods_per_schedulable_node()
    {
        var perPod = new Resources(500, 1L << 30);
        var fits = NodeRoom.Check([(Node("a"), new Resources(2000, 7L << 30)), (Node("b", taints: "dedicated=db:NoSchedule"), Resources.Zero), (Node("c", ready: false), Resources.Zero)],
            perPod, 2);
        Assert.Equal((false, 1, 2), (fits.Fits, fits.Fit, fits.Needed));
        Assert.Contains("a: free cpu 2 of 4, memory 1Gi of 8Gi -> 1 pods", fits.Detail);
        Assert.Contains("b: not schedulable", fits.Detail);
        Assert.True(NodeRoom.Check([(Node("a"), Resources.Zero)], perPod, 4).Fits);
    }

    [Fact]
    public void Nodes_and_pod_placements_are_parsed_from_the_api()
    {
        var nodes = KubernetesReader.ParseNodes("""
            {"items":[{"metadata":{"name":"n1"},"spec":{"taints":[{"key":"node.kubernetes.io/memory-pressure","effect":"NoSchedule"}]},
              "status":{"conditions":[{"type":"Ready","status":"True"},{"type":"MemoryPressure","status":"True"}],
                "capacity":{"cpu":"8","memory":"16336812Ki"},"allocatable":{"cpu":"7500m","memory":"15Gi"},
                "nodeInfo":{"kubeletVersion":"v1.35.5+k3s1","osImage":"K3s","kernelVersion":"6.18"}}}]}
            """);
        var n = Assert.Single(nodes);
        Assert.Equal(("n1", true, false, 7500L, 15L << 30, "v1.35.5+k3s1"), (n.Name, n.IsReady, n.AcceptsPods, n.Allocatable.CpuMillis, n.Allocatable.MemoryBytes, n.KubeletVersion));
        Assert.Equal(["node.kubernetes.io/memory-pressure:NoSchedule"], n.Taints);

        var pods = KubernetesReader.ParsePlacements("""
            {"items":[
              {"metadata":{"name":"api-6c4b-x1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"api-6c4b"}]},
               "spec":{"nodeName":"n1","containers":[{"resources":{"requests":{"cpu":"100m","memory":"192Mi"}}},{"resources":{"requests":{"cpu":"50m"}}}]},
               "status":{"phase":"Running"}},
              {"metadata":{"name":"api-6c4b-x2","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"api-6c4b"}]},
               "spec":{"containers":[{"resources":{"requests":{"cpu":"100m","memory":"192Mi"}}}]},
               "status":{"phase":"Pending","conditions":[{"type":"PodScheduled","status":"False","reason":"Unschedulable"}]}}]}
            """);
        Assert.Equal(("api", "n1", 150L, 192L << 20), (pods[0].Workload, pods[0].Node, pods[0].Requests.CpuMillis, pods[0].Requests.MemoryBytes));
        Assert.Equal(((string?)null, "Pending", "Unschedulable"), (pods[1].Node, pods[1].Phase, pods[1].Reason));
    }

    [Fact]
    public void Prometheus_vectors_and_matrices_keep_their_labels()
    {
        var vector = PrometheusReader.ParseVector("""
            {"status":"success","data":{"resultType":"vector","result":[{"metric":{"instance":"n1"},"value":[1796637249.1,"42.5"]},{"metric":{"instance":"n2"},"value":[1796637249.1,"NaN"]}]}}
            """);
        Assert.Equal(("n1", 42.5), (Assert.Single(vector).Labels["instance"], vector[0].Value));
        var matrix = PrometheusReader.ParseMatrix("""
            {"status":"success","data":{"resultType":"matrix","result":[{"metric":{"instance":"n1"},"values":[[1796637240,"1"],[1796637255,"2"]]}]}}
            """);
        Assert.Equal([1d, 2d], Assert.Single(matrix).Points.Select(p => p.Value));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796637255).UtcDateTime, matrix[0].Points[1].At);
    }

    sealed class Clock : IClock
    {
        public DateTime UtcNow => new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    }

    sealed class Metrics : IMetricsReader
    {
        public readonly List<string> Queries = [];
        public Dictionary<string, List<Sample>> Vectors { get; } = [];
        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct) => Task.FromResult<double?>(null);
        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Sample>>(Vectors.GetValueOrDefault(query) ?? []);
        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct)
        {
            Queries.Add(query);
            return Task.FromResult<IReadOnlyList<MetricSeries>>([]);
        }
    }

    static readonly MonitoringOptions Monitoring = new() { Services = [new MonitoredService { Name = "shop-api", Namespace = "shop", Workload = "api" }] };

    [Theory]
    [InlineData("node_cpu", "n1", null, "instance=\"n1\"")]
    [InlineData("workload_memory", null, "shop-api", "namespace=\"shop\",pod=~\"api-.*\"")]
    [InlineData("workload_rps", null, "shop-api", "service_name=\"shop-api\"")]
    public async Task Metric_ranges_render_only_allowlisted_series(string series, string? node, string? workload, string expected)
    {
        var metrics = new Metrics();
        var range = await new MetricRanges(metrics, Monitoring, new Clock()).RangeAsync(series, node, workload, 120, CancellationToken.None);
        Assert.Contains(expected, Assert.Single(metrics.Queries));
        Assert.Equal((30, new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc)), (range.StepSeconds, range.Start));
    }

    [Theory]
    [InlineData("up", "n1", null, "metrics.series")]
    [InlineData("node_cpu", "n1\"}) or vector(1", null, "metrics.node")]
    [InlineData("node_cpu", null, null, "metrics.node")]
    [InlineData("workload_cpu", null, "other", "metrics.workload")]
    public void Anything_outside_the_allowlist_is_refused(string series, string? node, string? workload, string code) =>
        Assert.Equal(code, Assert.Throws<DomainException>(() => new MetricRanges(new Metrics(), Monitoring, new Clock()).Query(series, node, workload)).Code);

    sealed class Nodes(IReadOnlyList<NodeState> nodes, IReadOnlyList<PodPlacement> pods) : INodeReader
    {
        public Task<IReadOnlyList<NodeState>> NodesAsync(CancellationToken ct) => Task.FromResult(nodes);
        public Task<IReadOnlyList<PodPlacement>> PlacementsAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PodPlacement>>(pods.Where(p => p.Namespace == @namespace).ToList());
    }

    static PodPlacement Pod(string name, string? node = "n1", string phase = "Running") =>
        new("shop", name, "api", node, phase, new Resources(500, 1L << 30), phase == "Pending" ? "Unschedulable" : null);

    [Fact]
    public async Task The_room_check_uses_metric_requests_across_namespaces_when_they_exist()
    {
        var metrics = new Metrics();
        var check = new NodeRoomCheck(new NodeQueries(new Nodes([Node("n1")], [Pod("api-1"), Pod("api-2"), Pod("api-3", null, "Pending")]), metrics, Monitoring));
        var hpa = new HpaState("shop", "api", 2, null, null, "api");
        var fromPods = await check.CheckAsync(new RaiseTarget("shop", "api", 6, TimeSpan.FromHours(1)), hpa, CancellationToken.None);
        Assert.Equal((true, 6, 4), (fromPods.Fits, fromPods.Fit, fromPods.Needed));

        metrics.Vectors[NodeQueries.RequestsQuery] =
        [
            new Sample(new Dictionary<string, string> { ["node"] = "n1", ["resource"] = "cpu" }, 3.5),
            new Sample(new Dictionary<string, string> { ["node"] = "n1", ["resource"] = "memory" }, 7L << 30),
        ];
        var full = await check.CheckAsync(new RaiseTarget("shop", "api", 6, TimeSpan.FromHours(1)), hpa, CancellationToken.None);
        Assert.Equal((false, 1), (full.Fits, full.Fit));
        Assert.Contains("4 extra replicas x (cpu 500m, memory 1Gi)", full.Detail);
    }

    [Fact]
    public void Node_status_renders_conditions_requests_and_waiting_pods()
    {
        var report = new NodeReport([new NodeStatus(Node("n1", memoryPressure: true), new Resources(3000, 7L << 30), true, new NodeUsage(40, 96.4, null),
            [Pod("api-1")])], [Pod("api-9", null, "Pending")]);
        var text = NodeQueries.Render(report);
        Assert.Contains("MemoryPressure=True", text);
        Assert.Contains("requested by pods: cpu 3 (75% of allocatable), memory 7Gi (88% of allocatable) across all namespaces", text);
        Assert.Contains("usage: cpu 40%, memory 96.4%, disk unknown (no node metrics)", text);
        Assert.Contains("shop/api-9 (api): Pending (Unschedulable)", text);
        Assert.Equal("no node named 'x'", NodeQueries.Render(report, "x"));
    }

    [Fact]
    public void The_autoscaler_target_is_read_for_the_room_check() =>
        Assert.Equal("api", KubernetesCapacityClient.ParseHpa("""
            {"metadata":{"name":"api-hpa","namespace":"shop"},"spec":{"maxReplicas":4,"scaleTargetRef":{"kind":"Deployment","name":"api"}}}
            """).ScaleTarget);
}
