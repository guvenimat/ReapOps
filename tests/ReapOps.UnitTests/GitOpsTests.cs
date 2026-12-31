using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NetArchTest.Rules;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.GitOps;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.GitOps;
using ReapOps.Infrastructure.GitOps;
using ReapOps.Infrastructure.Signals;

namespace ReapOps.UnitTests;

public class LimitRaiseTests
{
    static readonly Dictionary<string, LimitTarget> Targets = new()
    {
        ["shop/api"] = new("api.resources.limits", "2", "512Mi"),
        ["other/api"] = new("other.limits", "2", "512Mi"),
    };

    static (LimitRaise? Raise, string? Error) Resolve(string workload, string cpu, string memory) =>
        LimitRaise.Resolve(new Dictionary<string, string> { ["workload"] = workload, ["cpu"] = cpu, ["memory"] = memory }, Targets, ["shop"]);

    [Theory]
    [InlineData("api", "keep", "512Mi", "memory limit 512Mi")]
    [InlineData("shop/api", "1500m", "Keep", "cpu limit 1500m")]
    [InlineData("api", "2", "384Mi", "cpu limit 2, memory limit 384Mi")]
    public void A_valid_raise_names_only_what_changes(string workload, string cpu, string memory, string expected)
    {
        var (raise, error) = Resolve(workload, cpu, memory);
        Assert.Null(error);
        Assert.Equal(("shop/api", expected), (raise!.Key, raise.Describe()));
    }

    [Theory]
    [InlineData("web", "1", "keep", "no configured limit target")]
    [InlineData("other/api", "1", "keep", "no configured limit target")]
    [InlineData("api", "keep", "keep", "give a new cpu or memory limit")]
    [InlineData("api", "keep", "513Mi", "above the maximum 512Mi")]
    [InlineData("api", "2001m", "keep", "above the maximum 2")]
    [InlineData("api", "1.5", "keep", "cpu must look like")]
    [InlineData("api", "keep", "512M", "memory must look like")]
    [InlineData("api", "keep", "0Mi", "memory must look like")]
    [InlineData("api", "keep", "512Mi\nx: y", "memory must look like")]
    public void An_invalid_raise_is_explained(string workload, string cpu, string memory, string expected)
    {
        var (raise, error) = Resolve(workload, cpu, memory);
        Assert.Null(raise);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void A_limit_is_never_lowered()
    {
        var raise = Resolve("api", "1", "512Mi").Raise!;
        Assert.Null(raise.NotARaise(new("500m", "256Mi", true)));
        Assert.Contains("does not raise", raise.NotARaise(new("1000m", "256Mi", true)));
        Assert.Contains("does not raise", raise.NotARaise(new("500m", "1Gi", true)));
        Assert.Contains("no memory limit", raise.NotARaise(new("500m", null, true)));
    }

    [Fact]
    public void A_raise_is_live_only_after_the_rollout_with_the_same_values()
    {
        var raise = Resolve("api", "1", "512Mi").Raise!;
        Assert.True(raise.IsLive(new("1000m", "512Mi", true)));
        Assert.False(raise.IsLive(new("1", "512Mi", false)));
        Assert.False(raise.IsLive(new("1", "384Mi", true)));
    }
}

public class RateLimitCutTests
{
    static readonly Dictionary<string, RateLimitTarget> Targets = new()
    {
        ["auth"] = new("shop/limit-auth", ["/api/v1/auth"], 20),
        ["search"] = new("shop/limit-search", ["/api/v1/search", "/search"], 60),
        ["foreign"] = new("other/limit", ["/foreign"], 1),
    };

    static (RateLimitCut? Cut, string? Error) Resolve(string routes, string rate) =>
        RateLimitCut.Resolve(new Dictionary<string, string> { ["routes"] = routes, ["requests_per_minute"] = rate }, Targets, ["shop"]);

    [Theory]
    [InlineData("search", "search")]
    [InlineData("/api/v1/search", "search")]
    [InlineData("POST /api/v1/auth/login, /search", "auth, search")]
    [InlineData("/api/v1/auth/*,/api/v1/auth/login", "auth")]
    public void Routes_are_matched_by_name_or_path(string routes, string expected)
    {
        var (cut, error) = Resolve(routes, "60");
        Assert.Null(error);
        Assert.Equal(expected, cut!.Target);
    }

    [Theory]
    [InlineData("", "60", "routes is required")]
    [InlineData("/api/v1/orders", "60", "no configured rate limit; available: auth (/api/v1/auth); search (/api/v1/search, /search)")]
    [InlineData("/searching", "60", "no configured rate limit")]
    [InlineData("/", "60", "no configured rate limit")]
    [InlineData("foreign", "60", "no configured rate limit")]
    [InlineData("search", "0", "whole number above 0")]
    [InlineData("search", "60.5", "whole number above 0")]
    [InlineData("search", "59", "below the minimum 60 for search")]
    [InlineData("auth,search", "30", "below the minimum 60 for search")]
    public void An_invalid_cut_is_explained(string routes, string rate, string expected)
    {
        var (cut, error) = Resolve(routes, rate);
        Assert.Null(cut);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void A_limit_is_only_ever_lowered()
    {
        var cut = Resolve("auth,search", "100").Cut!;
        Assert.Null(cut.NotACut(new Dictionary<string, int?> { ["auth"] = 300, ["search"] = 1200 }));
        Assert.Contains("does not lower the current limit 100 of auth", cut.NotACut(new Dictionary<string, int?> { ["auth"] = 100, ["search"] = 1200 }));
        Assert.Contains("does not exist", cut.NotACut(new Dictionary<string, int?> { ["auth"] = 300, ["search"] = null }));
        Assert.False(cut.IsLive(new Dictionary<string, int?> { ["auth"] = 100, ["search"] = 1200 }));
        Assert.True(cut.IsLive(new Dictionary<string, int?> { ["auth"] = 100, ["search"] = 100 }));
    }

    [Theory]
    [InlineData("""{"average":300,"period":"1m"}""", 300)]
    [InlineData("""{"average":300,"period":"1m0s","burst":50}""", 300)]
    [InlineData("""{"average":5}""", 300)]
    [InlineData("""{"average":10,"period":2}""", 300)]
    [InlineData("""{"average":600,"period":"1h"}""", 10)]
    [InlineData("""{"average":0}""", null)]
    public void The_running_limit_is_read_per_minute(string limit, int? expected) =>
        Assert.Equal(expected, KubernetesReader.ParseRequestsPerMinute("{\"spec\":{\"rateLimit\":" + limit + "}}"));

    [Fact]
    public void A_middleware_of_another_kind_is_not_a_rate_limit() =>
        Assert.Null(KubernetesReader.ParseRequestsPerMinute("""{"spec":{"headers":{}}}"""));
}

public class PullRequestExecutorTests
{
    static readonly DateTime Start = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    const string Url = "https://github.com/example/shop/pull/7";

    sealed class World : IClock, IExecutionGate, IExecutionReader, IExecutionStore, IProposalReader, IGitOpsRepository, IWorkloadLimitsReader, IRateLimitReader,
        ICapacityOverrideCreator, ICapacityReader, INotifier, IIncidentReader
    {
        public DateTime UtcNow { get; set; } = Start;
        public bool Enabled = true;
        public Proposal? Proposal;
        public Execution? Execution;
        public WorkloadLimits? Limits = new("1", "256Mi", true);
        public PullRequest? Pr;
        public string? Refusal;
        public readonly List<ValuesChange> Opened = [];
        public int Polls;

        public bool IsConfigured { get; set; } = true;
        public Task<PullRequest?> FindAsync(string branch, CancellationToken ct) => Task.FromResult(Pr);
        public Task<PullRequest> OpenAsync(ValuesChange change, CancellationToken ct)
        {
            if (Refusal is not null) throw new GitOpsRefusedException(Refusal);
            Opened.Add(change);
            return Task.FromResult(Pr = new PullRequest(7, Url, PullRequestState.Open, null));
        }
        public Task<PullRequest> GetAsync(int number, CancellationToken ct)
        {
            Polls++;
            if (Refusal is not null) throw new GitOpsRefusedException(Refusal);
            return Task.FromResult(Pr!);
        }
        public int? Rate = 1200;
        public Task<int?> RequestsPerMinuteAsync(string @namespace, string middleware, CancellationToken ct) =>
            Task.FromResult((@namespace, middleware) == ("shop", "limit-search") ? Rate : null);
        public Task<WorkloadLimits?> LimitsAsync(string @namespace, string workload, CancellationToken ct) => Task.FromResult(Limits);

        public Task<bool> IsExecutionEnabledAsync(CancellationToken ct) => Task.FromResult(Enabled);
        public Task<KillSwitchState> KillSwitchAsync(CancellationToken ct) => Task.FromResult(new KillSwitchState(Enabled, null, null, null));
        public Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(Proposal is not null && Execution is null or { Status: ExecutionStatus.Held } ? [Proposal!.Id] : []);
        Task<Execution?> IExecutionReader.GetAsync(Guid proposalId, CancellationToken ct) => Task.FromResult(Execution);
        Task<IReadOnlyList<Execution>> IExecutionReader.OpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>(
            Execution is { Status: ExecutionStatus.Created or ExecutionStatus.Applied } ? [Execution] : []);
        public Task<IReadOnlyList<Execution>> ToVerifyAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>([]);
        Task<IReadOnlyList<Execution>> IExecutionReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>([]);
        public Task SaveAsync(Execution execution, string actor, CancellationToken ct)
        {
            Execution = execution;
            return Task.CompletedTask;
        }
        public Task<bool> SaveVerificationAsync(Execution execution, DateTime at, string actor, CancellationToken ct) => Task.FromResult(false);
        Task<Proposal?> IProposalReader.GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Proposal);
        Task<IReadOnlyList<Proposal>> IProposalReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Proposal>>([]);
        public Task<IReadOnlyList<Proposal>> PendingAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Proposal>>([]);

        public Task<bool> CreateAsync(CapacityOverride o, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string @namespace, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<CapacityOverride?> OverrideAsync(string @namespace, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CapacityOverride>> OverridesAsync(string @namespace, CancellationToken ct) => throw new NotSupportedException();
        public Task<HpaState?> HpaAsync(string @namespace, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task NotifyAsync(Notification notification, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<ReapOps.Domain.Incidents.Incident>> ActiveAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<ReapOps.Domain.Incidents.Incident?> IIncidentReader.GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<IncidentSummary>> ListAsync(ReapOps.Domain.Incidents.IncidentStatus? status, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReapOps.Domain.Incidents.MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();
    }

    readonly World _w = new();
    readonly ExecuteApprovedProposals _execute;

    public PullRequestExecutorTests()
    {
        var capacity = new CapacityOptions { Namespaces = ["shop"] };
        var options = new GitOpsOptions
        {
            Repo = "example/shop",
            FilePath = "values-reapops.json",
            Workloads = new() { ["shop/api"] = new() { ValuesPath = "api.resources.limits", MaxCpu = "2", MaxMemory = "512Mi" } },
            RateLimits = new() { ValuesPath = "rateLimits.requestsPerMinute", Routes = new() { ["search"] = new() { Middleware = "shop/limit-search", Paths = ["/search"], MinPerMinute = 60 } } },
        };
        _execute = new ExecuteApprovedProposals(_w, _w, _w, _w, _w, _w, _w, capacity, new ExecutionOptions(), _w, _w, null,
            new PullRequestExecutor(_w, _w, _w, options, capacity, _w, _w));
        var p = Proposal.Create(Guid.NewGuid(), Guid.NewGuid(), null, ActionCatalog.RaiseResources,
            new Dictionary<string, string> { ["workload"] = "api", ["cpu"] = "keep", ["memory"] = "512Mi" }, "Ayse", ApprovalPolicy.Default, Start);
        p.Approve("Bora", p.Hash, Start);
        _w.Proposal = p;
    }

    async Task<Execution> Run(double afterMinutes = 0)
    {
        _w.UtcNow += TimeSpan.FromMinutes(afterMinutes);
        await _execute.RunAsync(CancellationToken.None);
        return _w.Execution!;
    }

    [Fact]
    public async Task An_approved_raise_opens_one_pull_request_and_becomes_applied_only_after_the_rollout()
    {
        var e = await Run();
        Assert.Equal((ExecutionStatus.Created, "shop/api", Url), (e.Status, e.Target, e.PullRequestUrl));
        var change = Assert.Single(_w.Opened);
        Assert.Equal(($"reapops/p-{_w.Proposal!.Hash[..12]}", "api.resources.limits"), (change.Branch, change.ValuesPath));
        Assert.Equal([new("memory", "512Mi")], change.Values);
        Assert.Contains("| memory limit | 256Mi | 512Mi |", change.Body);
        Assert.DoesNotContain("Bora", change.Body);

        Assert.Equal(ExecutionStatus.Created, (await Run(2)).Status);
        _w.Pr = _w.Pr! with { State = PullRequestState.Merged, MergedAt = _w.UtcNow };
        e = await Run(2);
        Assert.Equal(ExecutionStatus.Created, e.Status);
        Assert.Contains("merged; waiting for shop/api to roll out", e.Message);
        _w.Limits = new("1", "512Mi", true);
        e = await Run(2);
        Assert.Equal((ExecutionStatus.Applied, Url), (e.Status, e.PullRequestUrl));
        Assert.Single(_w.Opened);
    }

    void ProposeCut(string rate)
    {
        var p = Proposal.Create(Guid.NewGuid(), Guid.NewGuid(), null, ActionCatalog.TightenRateLimit,
            new Dictionary<string, string> { ["routes"] = "/search", ["requests_per_minute"] = rate }, "Ayse", ApprovalPolicy.Default, Start);
        p.Approve("Bora", p.Hash, Start);
        _w.Proposal = p;
    }

    [Fact]
    public async Task An_approved_rate_limit_opens_a_pull_request_and_is_applied_when_the_ingress_has_it()
    {
        ProposeCut("120");
        var e = await Run();
        Assert.Equal((ExecutionStatus.Created, "search", Url), (e.Status, e.Target, e.PullRequestUrl));
        var change = Assert.Single(_w.Opened);
        Assert.Equal("rateLimits.requestsPerMinute", change.ValuesPath);
        Assert.Equal([new("search", "120")], change.Values);
        Assert.Contains("| search requests per minute | 1200 | 120 |", change.Body);
        _w.Pr = _w.Pr! with { State = PullRequestState.Merged, MergedAt = _w.UtcNow };
        Assert.Equal(ExecutionStatus.Created, (await Run(2)).Status);
        _w.Rate = 120;
        Assert.Equal(ExecutionStatus.Applied, (await Run(2)).Status);
    }

    [Fact]
    public async Task A_rate_limit_that_is_not_lower_opens_nothing()
    {
        ProposeCut("1200");
        Assert.Contains("does not lower", (await Run()).Message);
        Assert.Equal((ExecutionStatus.Failed, 0), (_w.Execution!.Status, _w.Opened.Count));
    }

    [Fact]
    public async Task A_closed_pull_request_is_a_rejection()
    {
        await Run();
        _w.Pr = _w.Pr! with { State = PullRequestState.Closed };
        Assert.Equal(ExecutionStatus.Rejected, (await Run(2)).Status);
    }

    [Fact]
    public async Task A_merge_that_never_rolls_out_fails()
    {
        await Run();
        _w.Pr = _w.Pr! with { State = PullRequestState.Merged, MergedAt = _w.UtcNow };
        Assert.Equal(ExecutionStatus.Created, (await Run(29)).Status);
        var e = await Run(2);
        Assert.Equal(ExecutionStatus.Failed, e.Status);
        Assert.Contains("did not roll out", e.Message);
    }

    [Fact]
    public async Task An_existing_pull_request_is_adopted_after_a_crash()
    {
        _w.Pr = new PullRequest(7, Url, PullRequestState.Open, null);
        var e = await Run();
        Assert.Equal((ExecutionStatus.Created, Url, 0), (e.Status, e.PullRequestUrl, _w.Opened.Count));
    }

    [Fact]
    public async Task The_kill_switch_and_the_current_limit_are_checked_first()
    {
        _w.Enabled = false;
        Assert.Equal(ExecutionStatus.Held, (await Run()).Status);
        _w.Enabled = true;
        _w.Limits = new("1", "1Gi", true);
        var e = await Run();
        Assert.Equal((ExecutionStatus.Failed, 0), (e.Status, _w.Opened.Count));
        Assert.Contains("does not raise the current limit 1Gi", e.Message);
    }

    [Fact]
    public async Task A_refused_token_fails_the_opening_but_not_a_pull_request_that_is_already_open()
    {
        _w.Refusal = "GitHub returned 403";
        Assert.Equal((ExecutionStatus.Failed, "GitHub returned 403"), ((await Run()).Status, _w.Execution!.Message));
        _w.Refusal = null;
        _w.Execution = null;
        await Run();
        _w.Refusal = "GitHub returned 401";
        Assert.Equal(ExecutionStatus.Created, (await Run(2)).Status);
    }

    [Fact]
    public async Task GitHub_is_asked_at_most_once_a_minute()
    {
        await Run();
        await Run(0.25);
        await Run(0.25);
        Assert.Equal(1, _w.Polls);
        await Run(1);
        Assert.Equal(2, _w.Polls);
    }

    [Fact]
    public async Task Without_a_token_the_action_stays_manual()
    {
        _w.IsConfigured = false;
        Assert.Equal(ExecutionStatus.Unsupported, (await Run()).Status);
    }

    [Fact]
    public void The_diagnosis_detection_and_verification_code_cannot_reach_git()
    {
        var types = Types.InAssembly(typeof(PullRequestExecutor).Assembly);
        Assert.True(types.That().ResideInNamespace("ReapOps.Application.Diagnosis").Or().ResideInNamespace("ReapOps.Application.Detection")
            .Or().HaveName(nameof(VerifyExecutions)).ShouldNot().HaveDependencyOn("ReapOps.Application.GitOps").GetResult().IsSuccessful);
    }
}

public class GitHubRepositoryTests
{
    sealed class FakeGitHub : HttpMessageHandler
    {
        public readonly Dictionary<string, string> Files = new() { ["main"] = "{}\n" };
        public readonly List<string> Calls = [];
        public JsonObject? Commit;
        public JsonObject? Pull;
        public HttpStatusCode? WriteFailure;
        public bool RateLimited;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            Calls.Add($"{req.Method} {path}");
            var body = req.Content is null ? null : JsonNode.Parse(await req.Content.ReadAsStringAsync(ct))!.AsObject();
            const string repo = "/repos/example/shop";
            if (body is not null && WriteFailure is { } failure)
            {
                var res = Json(failure, """{"message":"Resource not accessible by personal access token"}""");
                if (RateLimited) res.Headers.Add("x-ratelimit-remaining", "0");
                return res;
            }
            if (path == "/user") return Json(HttpStatusCode.OK, """{"id":42,"login":"example"}""");
            if (path.StartsWith($"{repo}/git/ref/heads/", StringComparison.Ordinal))
            {
                var branch = path[$"{repo}/git/ref/heads/".Length..];
                return Files.ContainsKey(branch) ? Json(HttpStatusCode.OK, """{"object":{"sha":"head1"}}""") : Json(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
            }
            if (path == $"{repo}/git/refs")
            {
                Assert.Equal("head1", body!["sha"]!.GetValue<string>());
                Files[body["ref"]!.GetValue<string>()["refs/heads/".Length..]] = Files["main"];
                return Json(HttpStatusCode.Created, "{}");
            }
            if (path == $"{repo}/contents/deploy/values-reapops.json" && req.Method == HttpMethod.Get)
            {
                var branch = Uri.UnescapeDataString(req.RequestUri.Query["?ref=".Length..]);
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Files[branch]), Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\\n");
                return Json(HttpStatusCode.OK, $$"""{"sha":"blob1","content":"{{encoded}}"}""");
            }
            if (path == $"{repo}/contents/deploy/values-reapops.json")
            {
                Commit = body;
                Files[body!["branch"]!.GetValue<string>()] = Encoding.UTF8.GetString(Convert.FromBase64String(body["content"]!.GetValue<string>()));
                return Json(HttpStatusCode.OK, "{}");
            }
            if (path == $"{repo}/pulls" && req.Method == HttpMethod.Post)
            {
                Pull = body;
                return Json(HttpStatusCode.Created, """{"number":7,"html_url":"https://github.com/example/shop/pull/7","state":"open","merged_at":null}""");
            }
            if (path == $"{repo}/pulls/7")
                return Json(HttpStatusCode.OK, """{"number":7,"html_url":"https://github.com/example/shop/pull/7","state":"closed","merged_at":"2026-12-31T12:00:00Z"}""");
            return Json(HttpStatusCode.OK, "[]");
        }

        static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    readonly FakeGitHub _github = new();
    readonly GitHubRepository _repository;
    static readonly ValuesChange Change = new("reapops/p-0123456789ab", "api.resources.limits", [new("memory", "512Mi")], "Raise api limits", "Body");

    public GitHubRepositoryTests() => _repository = new("test-token", new GitOpsOptions { Repo = "example/shop", FilePath = "deploy/values-reapops.json" }, _github);

    [Fact]
    public async Task Opening_writes_only_the_new_branch_and_never_merges()
    {
        var pr = await _repository.OpenAsync(Change, CancellationToken.None);
        Assert.Equal((7, PullRequestState.Open), (pr.Number, pr.State));
        Assert.Equal("{}\n", _github.Files["main"]);
        Assert.Equal("512Mi", JsonNode.Parse(_github.Files[Change.Branch])!["api"]!["resources"]!["limits"]!["memory"]!.GetValue<string>());
        Assert.Equal((Change.Branch, "42+example@users.noreply.github.com"),
            (_github.Commit!["branch"]!.GetValue<string>(), _github.Commit["committer"]!["email"]!.GetValue<string>()));
        Assert.Equal(("main", Change.Branch), (_github.Pull!["base"]!.GetValue<string>(), _github.Pull["head"]!.GetValue<string>()));
        Assert.DoesNotContain(_github.Calls, c => c.Contains("merge", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_retry_after_a_crash_reuses_the_branch_and_the_commit()
    {
        _github.Files[Change.Branch] = GitHubRepository.Apply("{}", Change.ValuesPath, Change.Values)!;
        await _repository.OpenAsync(Change, CancellationToken.None);
        Assert.Null(_github.Commit);
        Assert.NotNull(_github.Pull);
        Assert.DoesNotContain("POST /repos/example/shop/git/refs", _github.Calls);
    }

    [Fact]
    public async Task A_value_that_is_already_in_git_opens_nothing()
    {
        _github.Files["main"] = GitHubRepository.Apply("{}", Change.ValuesPath, Change.Values)!;
        await Assert.ThrowsAsync<GitOpsRefusedException>(() => _repository.OpenAsync(Change, CancellationToken.None));
        Assert.DoesNotContain(_github.Calls, c => !c.StartsWith("GET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_missing_permission_is_final_but_a_rate_limit_is_retried()
    {
        _github.WriteFailure = HttpStatusCode.Forbidden;
        var ex = await Assert.ThrowsAsync<GitOpsRefusedException>(() => _repository.OpenAsync(Change, CancellationToken.None));
        Assert.Contains("403", ex.Message);
        Assert.DoesNotContain("test-token", ex.Message);
        _github.RateLimited = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.OpenAsync(Change, CancellationToken.None));
    }

    [Fact]
    public async Task A_merged_pull_request_is_told_apart_from_a_closed_one()
    {
        var pr = await _repository.GetAsync(7, CancellationToken.None);
        Assert.Equal((PullRequestState.Merged, new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc)), (pr.State, pr.MergedAt!.Value));
    }

    [Fact]
    public void Editing_keeps_every_other_value()
    {
        var edited = GitHubRepository.Apply("""{"worker":{"resources":{"limits":{"cpu":"1"}}},"api":{"resources":{"limits":{"cpu":"2"}}}}""",
            "api.resources.limits", [new("memory", "512Mi")])!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(edited),
            JsonNode.Parse("""{"worker":{"resources":{"limits":{"cpu":"1"}}},"api":{"resources":{"limits":{"cpu":"2","memory":"512Mi"}}}}""")));
        Assert.Throws<GitOpsRefusedException>(() => GitHubRepository.Apply("not json", "a", Change.Values));
        Assert.Throws<GitOpsRefusedException>(() => GitHubRepository.Apply("""{"api":"x"}""", "api.resources", Change.Values));
    }

    [Theory]
    [InlineData(3, 2, 2, 2, 2, true)]
    [InlineData(2, 2, 2, 2, 2, false)]
    [InlineData(3, 1, 3, 2, 2, false)]
    [InlineData(3, 2, 3, 2, 2, false)]
    [InlineData(3, 2, 2, 1, 2, false)]
    public void Limits_come_from_the_workloads_own_container(int observed, int updated, int total, int available, int wanted, bool rolledOut)
    {
        var limits = KubernetesReader.ParseLimits($$$$"""
            {"metadata":{"name":"api","generation":3},"spec":{"replicas":{{{{wanted}}}},"template":{"spec":{"containers":[
              {"name":"proxy","resources":{"limits":{"memory":"64Mi"}}},{"name":"api","resources":{"limits":{"cpu":"1","memory":"256Mi"}}}]}}},
             "status":{"observedGeneration":{{{{observed}}}},"updatedReplicas":{{{{updated}}}},"replicas":{{{{total}}}},"availableReplicas":{{{{available}}}} }}
            """);
        Assert.Equal(new WorkloadLimits("1", "256Mi", rolledOut), limits);
    }
}
