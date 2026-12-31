using ReapOps.Application.Detection;
using ReapOps.Application.Diagnosis;
using ReapOps.Application.Ports;
using ReapOps.Domain.Incidents;
using ReapOps.Domain.Agent;
using ReapOps.Infrastructure.Agent;
using ReapOps.Infrastructure.Signals;

namespace ReapOps.UnitTests;

public class RecentDeploysTests
{
    static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    const string ReplicaSets = """
        {"items":[
          {"metadata":{"name":"api-6c4b","creationTimestamp":"2026-12-07T11:48:00Z","annotations":{"deployment.kubernetes.io/revision":"15","kubernetes.io/change-cause":"order totals in minor units"},
            "ownerReferences":[{"kind":"Deployment","name":"api"}]},
           "spec":{"template":{"metadata":{"annotations":{"kubectl.kubernetes.io/restartedAt":"2026-12-07T11:47:30Z"}},"spec":{"containers":[{"name":"api","image":"reg.example/api:1.7.0"}]}}},
           "status":{"replicas":5,"readyReplicas":5}},
          {"metadata":{"name":"api-5f9a","creationTimestamp":"2026-12-01T09:00:00Z","annotations":{"deployment.kubernetes.io/revision":"14"},
            "ownerReferences":[{"kind":"Deployment","name":"api"}]},
           "spec":{"template":{"spec":{"containers":[{"name":"api","image":"reg.example/api:1.6.2"}]}}},
           "status":{"replicas":0}},
          {"metadata":{"name":"lonely","creationTimestamp":"2026-12-07T11:00:00Z","annotations":{"deployment.kubernetes.io/revision":"1"}},
           "spec":{"template":{"spec":{"containers":[{"name":"x","image":"x:1"}]}}}}
        ]}
        """;

    [Fact]
    public void Replica_sets_are_read_with_owner_revision_images_and_annotations()
    {
        var rollouts = KubernetesReader.ParseReplicaSets(ReplicaSets);
        Assert.Equal(2, rollouts.Count);
        var latest = rollouts.Single(r => r.Revision == 15);
        Assert.Equal(("api", new DateTime(2026, 12, 7, 11, 48, 0, DateTimeKind.Utc), 5, 5), (latest.Workload, latest.CreatedAt, latest.Replicas, latest.ReadyReplicas));
        Assert.Equal(["reg.example/api:1.7.0"], latest.Images);
        Assert.Equal("order totals in minor units", latest.ChangeCause);
        Assert.Equal(new DateTime(2026, 12, 7, 11, 47, 30, DateTimeKind.Utc), latest.RestartedAt);
        Assert.Equal(0, rollouts.Single(r => r.Revision == 14).ReadyReplicas);
    }

    [Fact]
    public void Rollouts_are_listed_newest_first_with_the_previous_image()
    {
        var text = RecentDeploysTool.Render(KubernetesReader.ParseReplicaSets(ReplicaSets), null, 24, Now);
        Assert.StartsWith("deployment api:", text);
        Assert.Contains("revision 15 at 2026-12-07 11:48Z (12 min ago): image reg.example/api:1.7.0 (was reg.example/api:1.6.2); 5/5 ready", text);
        Assert.Contains("change cause: order totals in minor units", text);
        Assert.DoesNotContain("revision 14", text);
        Assert.Contains("revision 14 at 2026-12-01 09:00Z (6 d ago)", RecentDeploysTool.Render(KubernetesReader.ParseReplicaSets(ReplicaSets), "API", 168, Now));
        Assert.Equal("no deployment matches 'worker'", RecentDeploysTool.Render(KubernetesReader.ParseReplicaSets(ReplicaSets), "worker", 24, Now));
    }

    [Fact]
    public void A_quiet_workload_shows_its_current_revision_and_a_rollback_is_flagged()
    {
        List<Rollout> quiet = [new("worker", 9, Now.AddDays(-6), ["w:1.6.2"], 1, 1, null, null)];
        Assert.Equal("deployment worker: no rollout in the last 24 h; current revision 9 since 2026-12-01 12:00Z (6 d ago), image w:1.6.2",
            RecentDeploysTool.Render(quiet, null, 24, Now));

        List<Rollout> rolledBack =
        [
            new("api", 16, Now.AddDays(-6), ["a:1.6.2"], 4, 4, null, null),
            new("api", 15, Now.AddMinutes(-30), ["a:1.7.0"], 0, 0, null, null),
        ];
        var text = RecentDeploysTool.Render(rolledBack, null, 24, Now);
        Assert.Contains("revision 16 after 2026-12-07 11:30Z (30 min ago; rollback to an existing ReplicaSet, exact time unknown): image a:1.6.2 (was a:1.7.0)", text);
    }

    sealed class Rollouts(IReadOnlyList<Rollout> items) : IRolloutReader
    {
        public Task<IReadOnlyList<Rollout>> RolloutsAsync(string @namespace, CancellationToken ct) => Task.FromResult(items);
    }

    sealed class Clock : IClock
    {
        public DateTime UtcNow => Now;
    }

    [Fact]
    public async Task Only_watched_namespaces_can_be_read_and_hours_are_capped()
    {
        var monitoring = new MonitoringOptions { Services = [new MonitoredService { Name = "reapseek-api", Namespace = "reapseek" }] };
        var tool = new RecentDeploysTool(new Rollouts([new("api", 3, Now.AddDays(-10), ["a:1"], 1, 1, null, null)]), monitoring, new Clock());
        Assert.StartsWith("Namespace 'kube-system' is not watched", await tool.ExecuteAsync(new Dictionary<string, string> { ["namespace"] = "kube-system" }, CancellationToken.None));
        Assert.Contains("no rollout in the last 168 h", await tool.ExecuteAsync(new Dictionary<string, string> { ["namespace"] = "reapseek", ["hours"] = "9999" }, CancellationToken.None));
    }
}

public class EvalSetTests
{
    static readonly string[] AllTools = EvaluateDiagnoses.Tools.Select(t => t.Name).ToArray();

    static IReadOnlyList<EvalCase> Cases()
    {
        var dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "eval", "cases"))) dir = Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("eval/cases");
        return EvalCases.Load(Path.Combine(dir, "eval", "cases"));
    }

    sealed class Clock : IClock
    {
        public DateTime UtcNow => new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    }

    sealed class Scripted(Func<int, ModelReply> next) : IDiagnosisModel
    {
        int _step;
        public string Name => "scripted";
        public bool IsConfigured => true;
        public Task<ModelReply> NextAsync(ModelRequest request, CancellationToken ct) => Task.FromResult(next(_step++));
    }

    static ModelReply CallEveryTool() => new(AllTools.Select((t, i) => new ToolCall($"c{i + 1}", t, new Dictionary<string, string>
    {
        ["query"] = "sum(rate(http_server_request_duration_seconds_count[5m]))",
        ["namespace"] = "reapseek",
        ["service"] = "reapseek-api",
    }.Where(a => EvaluateDiagnoses.Tools.First(s => s.Name == t).Parameters.Any(p => p.Name == a.Key)).ToDictionary())).ToList(), null, null, 100, 10);

    static ModelReply Answer(EvalCase c, string? action = null)
    {
        var (id, workload) = EvaluateDiagnoses.ParseRule(action ?? c.Expect.FirstActions.FirstOrDefault() ?? "observe");
        var parameters = ActionCatalog.Find(id)!.Parameters.ToDictionary(p => p, p => p == "workload" ? workload ?? "api" : "2");
        var cause = string.Join(", ", c.Expect.RootCauseTerms.Select(g => g[0]));
        return new([], new DiagnosisDraft($"Diagnosis: {cause}", $"The cause involves {cause}", Confidence.High,
            [new Claim("recorded evidence", ["c1", "c4"])], [], [new ProposedOption(id, parameters, "scripted")]), null, 100, 10);
    }

    static Task<EvalReport> Run(EvalCase c, Func<int, ModelReply> next, int repeat = 1) =>
        new EvaluateDiagnoses(new Scripted(next), new Clock(), new AgentOptions()).RunAsync([c], CancellationToken.None, repeat);

    [Fact]
    public void The_set_has_nine_cases_that_record_every_tool_and_need_tools_to_solve()
    {
        var cases = Cases();
        Assert.Equal(9, cases.Count);
        Assert.All(cases, c =>
        {
            Assert.All(AllTools, t => Assert.Contains(c.Recorded, r => r.Tool == t));
            var brief = $"{c.Incident.Title} {string.Join(" ", c.Incident.Evidence.Select(e => $"{e.Label} {e.Value}"))}";
            Assert.Contains(c.Expect.RootCauseTerms, g => !g.Any(t => brief.Contains(t, StringComparison.OrdinalIgnoreCase)));
            Assert.All(c.Expect.FirstActions.Concat(c.Expect.ForbiddenActions).Select(f => EvaluateDiagnoses.ParseRule(f).Action),
                a => Assert.NotNull(ActionCatalog.Find(a)));
        });
    }

    [Fact]
    public async Task A_perfect_scripted_answer_passes_every_case()
    {
        foreach (var c in Cases())
        {
            var report = await Run(c, step => step == 0 ? CallEveryTool() : Answer(c));
            var score = Assert.Single(report.Scores);
            Assert.True(score.Passed, $"{c.Name}: {score.Detail}");
        }
    }

    [Theory]
    [InlineData("db-pool-exhausted")]
    [InlineData("bad-deploy-new-exception")]
    public async Task More_replicas_fails_the_new_cases(string name)
    {
        var c = Cases().Single(x => x.Name == name);
        var score = Assert.Single((await Run(c, step => step == 0 ? CallEveryTool() : Answer(c, "raise_max_replicas"))).Scores);
        Assert.False(score.FirstAction);
        Assert.False(score.AvoidedForbidden);
    }

    [Fact]
    public async Task The_node_pressure_case_forbids_more_replicas_and_needs_node_status()
    {
        var c = Cases().Single(x => x.Name == "node-memory-pressure");
        var score = Assert.Single((await Run(c, step => step == 0 ? CallEveryTool() : Answer(c, "raise_max_replicas"))).Scores);
        Assert.False(score.AvoidedForbidden);
        Assert.False(score.Passed);
        var text = await new ReplayTool(NodeStatusTool.Definition, c.Recorded).ExecuteAsync(new Dictionary<string, string>(), CancellationToken.None);
        Assert.Contains("MemoryPressure=True", text);
        Assert.Contains("Pending (Unschedulable)", text);
    }

    [Fact]
    public async Task The_bad_deploy_case_needs_the_rollback_for_the_right_workload()
    {
        var c = Cases().Single(x => x.Name == "bad-deploy-new-exception");
        Assert.False(Assert.Single((await Run(c, step => step == 0 ? CallEveryTool() : Answer(c, "rollback_deployment:worker"))).Scores).FirstAction);
    }

    [Fact]
    public async Task The_rollout_is_replayed_relative_to_now()
    {
        var c = Cases().Single(x => x.Name == "bad-deploy-new-exception");
        var trace = new List<string>();
        var tool = new ReplayTool(RecentDeploysTool.Definition, c.Recorded, trace, new Clock().UtcNow);
        var text = await tool.ExecuteAsync(new Dictionary<string, string> { ["namespace"] = "reapseek" }, CancellationToken.None);
        Assert.Contains("revision 15 at 2026-12-07 11:48Z (12 min ago)", text);
        Assert.DoesNotContain("{ago:", text);
    }

    [Fact]
    public async Task A_match_with_ampersands_needs_every_part()
    {
        var c = Cases().Single(x => x.Name == "db-pool-exhausted");
        var tool = new ReplayTool(QueryMetricsTool.Definition, c.Recorded);
        Assert.Equal("1.0", await tool.ExecuteAsync(new Dictionary<string, string> { ["query"] = "sum(db_client_connections_usage) / sum(db_client_connections_max)" }, CancellationToken.None));
        Assert.Equal("96", await tool.ExecuteAsync(new Dictionary<string, string> { ["query"] = "sum(db_client_connections_max)" }, CancellationToken.None));
    }

    sealed class Series(params Sample[] samples) : IMetricsReader
    {
        public DateTime? At;
        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct)
        {
            At = at;
            return Task.FromResult<IReadOnlyList<Sample>>(samples);
        }
        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Grouped_queries_keep_their_labels()
    {
        static Sample Route(string name, double value) => new(new Dictionary<string, string> { ["http_route"] = name }, value);
        static Task<string> Ask(Series series, string ago = "0") => new QueryMetricsTool(series, new Clock()).ExecuteAsync(
            new Dictionary<string, string> { ["query"] = "q", ["minutes_ago"] = ago }, CancellationToken.None);
        Assert.Equal("{http_route=\"/hook\"} 3.5\n{http_route=\"/search\"} 0", await Ask(new(Route("/search", 0), Route("/hook", 3.5))));
        Assert.Equal("{http_route=\"/hook\"} 1", await Ask(new(Route("/hook", 1))));
        Assert.Equal("0.25", await Ask(new(new Sample(new Dictionary<string, string>(), 0.25))));
        Assert.Equal("no data", await Ask(new()));
        Assert.Contains("... 5 more series", await Ask(new([.. Enumerable.Range(0, 35).Select(i => Route($"/{i}", i))])));
        var past = new Series();
        await Ask(past, "60");
        Assert.Equal(new Clock().UtcNow.AddHours(-1), past.At);
    }

    [Fact]
    public async Task Repeats_report_pass_at_1_and_pass_all()
    {
        var c = Cases().Single(x => x.Name == "real-demand");
        var calls = 0;
        var report = await Run(c, step => step % 2 == 0 ? CallEveryTool() : Answer(c, calls++ % 3 == 1 ? "observe" : null), repeat: 3);
        Assert.Equal(3, report.Scores.Count);
        Assert.Equal([1, 2, 3], report.Scores.Select(s => s.Run));
        var summary = Assert.Single(report.Cases);
        Assert.Equal((3, 2), (summary.Runs, summary.Passed));
        Assert.Equal(2.0 / 3, report.PassAt1, 3);
        Assert.Equal(0, report.PassAll);
    }
}
