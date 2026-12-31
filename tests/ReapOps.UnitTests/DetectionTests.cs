using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Incidents;

namespace ReapOps.UnitTests;

public class DetectionTests
{
    sealed class FakeClock : IClock
    {
        public DateTime UtcNow { get; set; } = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
    }

    sealed class FakeMetrics : IMetricsReader
    {
        public double Ratio { get; set; }
        public bool Down { get; set; }
        public Func<string, DateTime?, double?>? Series { get; set; }

        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct) =>
            Down ? throw new HttpRequestException("connection refused")
            : Task.FromResult(Series is not null && query.StartsWith("orders", StringComparison.Ordinal) ? Series(query, at) : Ratio);

        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["errors"]);

        public Dictionary<string, List<Sample>> Vectors { get; } = [];

        public Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) =>
            Down ? throw new HttpRequestException("connection refused") : Task.FromResult<IReadOnlyList<Sample>>(Vectors.GetValueOrDefault(query) ?? []);

        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MetricSeries>>([]);
    }

    sealed class FakeNodes : ReapOps.Application.Nodes.INodeReader
    {
        public List<ReapOps.Domain.Nodes.NodeState> Nodes { get; set; } = [];
        public bool Down { get; set; }
        public Task<IReadOnlyList<ReapOps.Domain.Nodes.NodeState>> NodesAsync(CancellationToken ct) =>
            Down ? throw new HttpRequestException("forbidden") : Task.FromResult<IReadOnlyList<ReapOps.Domain.Nodes.NodeState>>(Nodes);
        public Task<IReadOnlyList<ReapOps.Domain.Nodes.PodPlacement>> PlacementsAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Nodes.PodPlacement>>([]);
    }

    sealed class FakeCluster : IClusterReader
    {
        public WorkloadSnapshot Snapshot { get; set; } = new([], []);

        public Task<WorkloadSnapshot> SnapshotAsync(string @namespace, CancellationToken ct) => Task.FromResult(Snapshot);
    }

    sealed class FakeStore : IIncidentReader, IIncidentStore
    {
        public readonly Dictionary<Guid, Incident> Incidents = [];
        public readonly List<(string Kind, NotifyDecision Decision)> Notifications = [];
        public List<MaintenanceWindow> Windows { get; } = [];

        public Task<IReadOnlyList<Incident>> ActiveAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Incident>>(Incidents.Values.Where(i => i.IsActive).ToList());
        public Task<Incident?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Incidents.GetValueOrDefault(id));
        public Task<IReadOnlyList<IncidentSummary>> ListAsync(IncidentStatus? status, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct) => Task.FromResult<IReadOnlyList<MaintenanceWindow>>(Windows);
        public Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct) => Task.FromResult(Notifications.Count(n => n.Decision == NotifyDecision.Send));

        public Task SaveAsync(Incident incident, CancellationToken ct)
        {
            Incidents[incident.Id] = incident;
            return Task.CompletedTask;
        }

        public Task RecordNotificationAsync(Guid incidentId, string kind, NotifyDecision decision, DateTime at, CancellationToken ct)
        {
            Notifications.Add((kind, decision));
            return Task.CompletedTask;
        }
    }

    sealed class FakeNotifier : INotifier
    {
        public readonly List<Notification> Sent = [];

        public Task NotifyAsync(Notification notification, CancellationToken ct)
        {
            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }

    readonly FakeClock _clock = new();
    readonly FakeMetrics _metrics = new();
    readonly FakeCluster _cluster = new();
    readonly FakeStore _store = new();
    readonly FakeNotifier _notifier = new();

    DetectIncidents Detector() => new(_metrics, _cluster, _store, _store, _notifier, _clock, new MonitoringOptions
    {
        ConsoleUrl = "http://console.test",
        Services =
        [
            new MonitoredService
            {
                Name = "shop",
                Namespace = "shop",
                Slos = [new SloDefinition { Name = "availability", Objective = 0.995, ErrorRatioQuery = "errors[{window}]" }],
            },
        ],
    });

    readonly FakeNodes _nodes = new();
    DetectIncidents? _clusterDetector;

    DetectIncidents ClusterDetector() => _clusterDetector ??= new(_metrics, _cluster, _store, _store, _notifier, _clock, new MonitoringOptions
    {
        Cluster = new ClusterMonitoring
        {
            Thresholds =
            [
                new ThresholdDefinition { Name = "disk-available", Query = "disk", Warn = 15, Critical = 8, Direction = "below", LabelKey = "instance", Unit = "%" },
                new ThresholdDefinition { Name = "cpu-busy", Query = "cpu", Warn = 90, Direction = "above", For = "15m", LabelKey = "instance", Unit = "%" },
                new ThresholdDefinition { Name = "pod-memory-near-limit", Query = "podmem", Warn = 90, LabelKey = "namespace,pod", Unit = "%" },
            ],
        },
    }, _nodes);

    static Sample S(double value, params (string Key, string Value)[] labels) => new(labels.ToDictionary(l => l.Key, l => l.Value), value);

    static ReapOps.Domain.Nodes.NodeState Node(string name, params (string Type, string Status)[] conditions) =>
        new(name, conditions.ToDictionary(c => c.Type, c => c.Status), new(4000, 8L << 30), new(3800, 7L << 30), "v1.35.5", "K3s", "6.18", [], false);

    [Fact]
    public async Task Threshold_rules_open_one_incident_per_label_value_with_the_worst_severity()
    {
        _metrics.Vectors["disk"] = [S(12, ("instance", "node-a"), ("mountpoint", "/var")), S(6, ("instance", "node-a"), ("mountpoint", "/")), S(40, ("instance", "node-b"))];
        _metrics.Vectors["podmem"] = [S(95, ("namespace", "shop"), ("pod", "api-1"))];
        await ClusterDetector().RunAsync(CancellationToken.None);
        var incidents = _store.Incidents.Values.ToDictionary(i => i.Fingerprint.ToString());
        Assert.Equal(["cluster/threshold:disk-available/node-a", "cluster/threshold:pod-memory-near-limit/shop/api-1"], incidents.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Severity.Critical, incidents["cluster/threshold:disk-available/node-a"].Severity);
        Assert.Contains("6%", incidents["cluster/threshold:disk-available/node-a"].Title);

        _metrics.Vectors["disk"] = [S(30, ("instance", "node-a"))];
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ClusterDetector().RunAsync(CancellationToken.None);
        Assert.NotNull(_store.Incidents.Values.Single(i => i.Fingerprint.Kind == "threshold:disk-available").ClearedAt);
        Assert.Null(_store.Incidents.Values.Single(i => i.Fingerprint.Kind == "threshold:pod-memory-near-limit").ClearedAt);
    }

    [Fact]
    public async Task A_threshold_with_for_opens_only_after_it_held_long_enough_and_resets_when_it_clears()
    {
        _metrics.Vectors["cpu"] = [S(97, ("instance", "node-a"))];
        await ClusterDetector().RunAsync(CancellationToken.None);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
        await ClusterDetector().RunAsync(CancellationToken.None);
        Assert.Empty(_store.Incidents);

        _metrics.Vectors["cpu"] = [S(50, ("instance", "node-a"))];
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ClusterDetector().RunAsync(CancellationToken.None);
        _metrics.Vectors["cpu"] = [S(97, ("instance", "node-a"))];
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ClusterDetector().RunAsync(CancellationToken.None);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(14);
        await ClusterDetector().RunAsync(CancellationToken.None);
        Assert.Empty(_store.Incidents);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ClusterDetector().RunAsync(CancellationToken.None);
        var incident = Assert.Single(_store.Incidents.Values);
        Assert.Equal(("cluster/threshold:cpu-busy/node-a", Severity.Warning), (incident.Fingerprint.ToString(), incident.Severity));
        Assert.Contains(incident.Evidence, e => e.Label == "Held for" && e.Value.StartsWith("15 min", StringComparison.Ordinal));

        _clusterDetector = null;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ClusterDetector().RunAsync(CancellationToken.None);
        Assert.True(incident.IsActive);
    }

    [Fact]
    public async Task Node_conditions_open_incidents_from_the_api_and_unreadable_nodes_keep_them_open()
    {
        _nodes.Nodes = [Node("node-a", ("Ready", "True"), ("MemoryPressure", "True"), ("DiskPressure", "False")), Node("node-b", ("Ready", "Unknown"))];
        await ClusterDetector().RunAsync(CancellationToken.None);
        var keys = _store.Incidents.Values.Select(i => (i.Fingerprint.ToString(), i.Severity)).Order().ToList();
        Assert.Equal([("cluster/node_memory_pressure/node-a", Severity.Critical), ("cluster/node_not_ready/node-b", Severity.Critical)], keys);

        _nodes.Down = true;
        _metrics.Down = true;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        var result = await ClusterDetector().RunAsync(CancellationToken.None);
        Assert.Equal(0, result.Resolved);
        Assert.Contains("cluster nodes", result.Unavailable);
        Assert.Contains(_store.Incidents.Values, i => i.Fingerprint.ToString() == "cluster/signal_unavailable/nodes" && i.IsActive);
        Assert.All(_store.Incidents.Values.Where(i => i.Fingerprint.Kind.StartsWith("node_", StringComparison.Ordinal)), i => Assert.Null(i.ClearedAt));

        _nodes.Down = false;
        _metrics.Down = false;
        _nodes.Nodes = [Node("node-a", ("Ready", "True")), Node("node-b", ("Ready", "True"))];
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ClusterDetector().RunAsync(CancellationToken.None);
        Assert.All(_store.Incidents.Values, i => Assert.NotNull(i.ClearedAt));
    }

    [Fact]
    public async Task A_burning_slo_opens_one_incident_and_notifies_once()
    {
        _metrics.Ratio = 0.2;
        var first = await Detector().RunAsync(CancellationToken.None);
        _clock.UtcNow = _clock.UtcNow.AddSeconds(30);
        var second = await Detector().RunAsync(CancellationToken.None);

        Assert.Equal(1, first.Opened);
        Assert.Equal(0, second.Opened);
        var incident = Assert.Single(_store.Incidents.Values);
        Assert.Equal(Severity.Critical, incident.Severity);
        Assert.Contains(incident.Evidence, e => e.Query == "errors[1h]");
        var sent = Assert.Single(_notifier.Sent);
        Assert.StartsWith("[Critical]", sent.Subject);
        Assert.Contains($"http://console.test/#/incidents/{incident.Id}", sent.Body);
    }

    [Fact]
    public async Task Recovery_resolves_after_the_recovery_period_and_says_so()
    {
        _metrics.Ratio = 0.2;
        await Detector().RunAsync(CancellationToken.None);
        _metrics.Ratio = 0;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await Detector().RunAsync(CancellationToken.None);
        Assert.True(_store.Incidents.Values.Single().IsActive);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(11);
        var result = await Detector().RunAsync(CancellationToken.None);

        Assert.Equal(1, result.Resolved);
        Assert.False(_store.Incidents.Values.Single(i => i.Fingerprint.Kind.StartsWith("slo_burn")).IsActive);
        Assert.StartsWith("[Resolved]", _notifier.Sent.Last().Subject);
    }

    [Fact]
    public async Task Losing_the_metrics_keeps_open_incidents_open_and_raises_its_own_incident()
    {
        _metrics.Ratio = 0.2;
        await Detector().RunAsync(CancellationToken.None);
        _metrics.Down = true;
        for (var i = 0; i < 3; i++)
        {
            _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
            await Detector().RunAsync(CancellationToken.None);
        }

        var active = _store.Incidents.Values.Where(i => i.IsActive).Select(i => i.Fingerprint.Kind).Order().ToList();
        Assert.Equal([DetectIncidents.SignalUnavailable, "slo_burn:availability"], active);
    }

    [Fact]
    public async Task Maintenance_windows_record_but_do_not_send()
    {
        _store.Windows.Add(new MaintenanceWindow("shop", _clock.UtcNow.AddMinutes(-1), _clock.UtcNow.AddHours(1), "planned deploy"));
        _metrics.Ratio = 0.2;
        await Detector().RunAsync(CancellationToken.None);

        Assert.Empty(_notifier.Sent);
        Assert.Contains(_store.Notifications, n => n.Decision == NotifyDecision.Maintenance);
    }

    [Fact]
    public async Task Orders_stopping_at_a_busy_hour_opens_an_anomaly_incident()
    {
        var now = _clock.UtcNow;
        _metrics.Series = (_, at) => at is null ? 2 : 40 + (now - at.Value).Days;
        var detector = new DetectIncidents(_metrics, _cluster, _store, _store, _notifier, _clock, new MonitoringOptions
        {
            Services = [new MonitoredService { Name = "shop", Anomalies = [new AnomalyDefinition { Name = "orders", Query = "orders_per_minute", Direction = "down" }] }],
        });
        await detector.RunAsync(CancellationToken.None);

        var incident = Assert.Single(_store.Incidents.Values);
        Assert.Equal("anomaly:orders", incident.Fingerprint.Kind);
        Assert.Contains("below its usual level", incident.Title);
        Assert.Contains(incident.Evidence, e => e.Value == "44");
    }

    [Fact]
    public async Task Cluster_conditions_open_incidents_next_to_slo_ones()
    {
        _cluster.Snapshot = new WorkloadSnapshot([new AutoscalerState("api", 8, 4, 8, 8)], []);
        var result = await Detector().RunAsync(CancellationToken.None);

        Assert.Equal(1, result.Opened);
        Assert.Equal("autoscaler_at_max", _store.Incidents.Values.Single().Fingerprint.Kind);
    }
}
