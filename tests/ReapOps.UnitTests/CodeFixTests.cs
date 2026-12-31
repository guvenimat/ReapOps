using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.Diagnosis;
using ReapOps.Application.GitOps;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.GitOps;
using ReapOps.Domain.Incidents;
using ReapOps.Infrastructure.Agent;
using ReapOps.Infrastructure.GitOps;

namespace ReapOps.UnitTests;

static class SampleRepo
{
    public const string Code = "src/Shop/Cart.cs";
    public const string Test = "tests/Shop/CartTests.cs";

    public static readonly CodeFixOptions Options = new()
    {
        SourcePaths = ["src/"], TestPaths = ["tests/"], DeniedSegments = ["Migrations"], Extensions = [".cs"], MaxFiles = 2, MaxChangedLines = 6, MaxSteps = 8, MaxTokens = 1000,
    };

    public static readonly Dictionary<string, string> Files = new()
    {
        [Code] = "class Cart\r\n{\r\n    int Total(int a) => a / 0;\r\n}\r\n",
        [Test] = "class CartTests\n{\n    void Adds() { }\n}\n",
        ["src/Shop/Migrations/One.cs"] = "class One { }\n",
        ["src/Shop/Shop.csproj"] = "<Project />",
        [".github/workflows/ci.yml"] = "on: push",
    };

    public static CodeWorkspace Workspace(Dictionary<string, string>? current = null) => new(Files, current ?? Files, Options.Policy());
}

public class CodeWorkspaceTests
{
    readonly CodeWorkspace _w = SampleRepo.Workspace();

    void Fix() => Assert.Null(_w.Edit(SampleRepo.Code, "a / 0", "a"));
    void AddTest() => Assert.Null(_w.Edit(SampleRepo.Test, "    void Adds() { }\n", "    void Adds() { }\n    void Totals() { }\n"));

    [Fact]
    public void Only_configured_code_is_visible() =>
        Assert.Equal([SampleRepo.Code, "src/Shop/Migrations/One.cs", SampleRepo.Test], _w.Paths);

    [Theory]
    [InlineData("src/Shop/Migrations/Two.cs")]
    [InlineData("src/Shop/Shop.csproj")]
    [InlineData(".github/workflows/x.cs")]
    [InlineData("deploy/x.cs")]
    [InlineData("src/../.github/x.cs")]
    [InlineData("src//x.cs")]
    [InlineData("/src/x.cs")]
    [InlineData("src\\x.cs")]
    [InlineData("src/a\nb.cs")]
    public void Other_paths_cannot_be_written(string path) => Assert.Contains("may not be created", _w.Create(path, "class X { }"));

    [Fact]
    public void An_edit_needs_one_exact_match_and_keeps_the_line_endings()
    {
        Assert.Contains("not found", _w.Edit(SampleRepo.Code, "a / 1", "a"));
        Assert.Contains("more than once", _w.Edit(SampleRepo.Code, "t", "x"));
        Assert.Null(_w.Edit(SampleRepo.Code, "{\n    int Total(int a) => a / 0;", "{\n    int Total(int a) => a;"));
        Assert.Equal("class Cart\r\n{\r\n    int Total(int a) => a;\r\n}\r\n", _w.Changes.Single().Content);
    }

    [Fact]
    public void Existing_tests_cannot_be_weakened()
    {
        Assert.Contains("void Adds()", _w.Edit(SampleRepo.Test, "    void Adds() { }\n", ""));
        AddTest();
        Assert.Contains("void Adds()", _w.Edit(SampleRepo.Test, "void Adds()", "void Skipped()"));
        Assert.Null(_w.Edit(SampleRepo.Test, "void Totals()", "void Sums()"));
    }

    [Fact]
    public void A_change_needs_code_and_a_test_and_stays_small()
    {
        Assert.Equal("nothing was changed", _w.Problem());
        AddTest();
        Assert.Contains("only tests", _w.Problem());
        Fix();
        Assert.Null(_w.Problem());
        Assert.Null(_w.Create("src/Shop/New.cs", "class New { }"));
        Assert.Contains("3 files", _w.Problem());

        var other = SampleRepo.Workspace();
        Assert.Null(other.Edit(SampleRepo.Code, "a / 0", "a"));
        Assert.Contains("no test was changed", other.Problem());
        Assert.Null(other.Create("tests/Shop/Big.cs", string.Join('\n', Enumerable.Range(0, 9))));
        Assert.Contains("lines were changed", other.Problem());
    }

    [Fact]
    public void A_repair_is_measured_against_the_base_but_commits_only_its_own_files()
    {
        Fix();
        AddTest();
        var pushed = new Dictionary<string, string>(SampleRepo.Files);
        foreach (var c in _w.Changes) pushed[c.Path] = c.Content;
        var repair = SampleRepo.Workspace(pushed);
        Assert.Equal("nothing was changed", repair.Problem());
        Assert.Null(repair.Edit(SampleRepo.Test, "void Totals()", "void Sums()"));
        Assert.Null(repair.Problem());
        Assert.Equal(SampleRepo.Test, repair.Changes.Single().Path);
    }
}

sealed class ScriptedModel(params ToolCall[][] steps) : IDiagnosisModel
{
    public readonly List<ModelRequest> Requests = [];
    public string? Refusal;
    public Exception? Error;
    public int Tokens = 10;
    int _next;

    public string Name => "scripted";
    public bool IsConfigured { get; set; } = true;

    public Task<ModelReply> NextAsync(ModelRequest request, CancellationToken ct)
    {
        Requests.Add(request with { Transcript = [.. request.Transcript] });
        if (Error is not null) throw Error;
        return Task.FromResult(new ModelReply(steps.Length == 0 ? [] : steps[_next++ % steps.Length], null, Refusal, Tokens, 1));
    }

    public static ToolCall Call(string name, params (string Key, string Value)[] args) =>
        new(Guid.NewGuid().ToString("N"), name, args.ToDictionary(a => a.Key, a => a.Value));

    public static ToolCall[][] Fix =>
    [
        [Call("search_code", ("text", "total")), Call("read_file", ("path", SampleRepo.Code))],
        [Call("edit_file", ("path", SampleRepo.Code), ("old_text", "a / 0"), ("new_text", "a"))],
        [Call("submit_fix", ("title", "Fix the total"), ("explanation", "x"))],
        [Call("edit_file", ("path", SampleRepo.Test), ("old_text", "{ }\n"), ("new_text", "{ }\n    void Totals() { }\n"))],
        [Call("submit_fix", ("title", "Fix the total"), ("explanation", "It divided by zero. Ask dev@example.com"))],
    ];
}

public class CodeFixAgentTests
{
    static Task<CodeFixDraft> Run(ScriptedModel model) => new CodeFixAgent(model, SampleRepo.Options).RunAsync("password=hunter2 fails", SampleRepo.Workspace(), CancellationToken.None);

    [Fact]
    public async Task A_fix_is_submitted_only_with_a_test()
    {
        var model = new ScriptedModel(ScriptedModel.Fix);
        var draft = await Run(model);
        Assert.Null(draft.Failure);
        Assert.Equal(("Fix the total", 2), (draft.Title, draft.Changes.Count));
        Assert.DoesNotContain("dev@example.com", draft.Explanation);
        Assert.DoesNotContain("hunter2", model.Requests[0].Transcript[0].Text);
        Assert.Contains($"{SampleRepo.Code}:3:", model.Requests[1].Transcript[^1].Results[0].Content);
        Assert.Contains("3\t    int Total", model.Requests[1].Transcript[^1].Results[1].Content);
        Assert.True(model.Requests[3].Transcript[^1].Results[0].IsError);
    }

    [Fact]
    public async Task Giving_up_refusals_silence_and_budgets_end_without_a_change()
    {
        Assert.Contains("no safe fix: not here", (await Run(new([ScriptedModel.Call("give_up", ("reason", "not here"))]))).Failure);
        Assert.Contains("declined", (await Run(new() { Refusal = "policy" })).Failure);
        Assert.Contains("stopped without", (await Run(new())).Failure);
        Assert.Contains("token budget", (await Run(new([ScriptedModel.Call("list_files")]) { Tokens = 600 })).Failure);
        Assert.Contains("8 steps", (await Run(new([ScriptedModel.Call("list_files")]))).Failure);
    }

    [Fact]
    public async Task Bad_tool_calls_are_answered_with_an_error()
    {
        var model = new ScriptedModel([ScriptedModel.Call("run_shell"), ScriptedModel.Call("read_file", ("path", ".github/workflows/ci.yml")), ScriptedModel.Call("search_code", ("text", "a"))],
            [ScriptedModel.Call("give_up", ("reason", "x"))]);
        await Run(model);
        Assert.All(model.Requests[1].Transcript[^1].Results, r => Assert.True(r.IsError));
    }

    [Fact]
    public void Without_actions_the_model_is_not_offered_a_diagnosis()
    {
        static string Request(IReadOnlyList<CatalogAction> actions) =>
            OpenAiCompatibleModel.BuildRequest("m", new ModelRequest(Guid.Empty, "s", [AgentTurn.Brief("b")], [new("read_file", "d", [])], actions)).ToJsonString();
        Assert.DoesNotContain(OpenAiCompatibleModel.SubmitTool, Request([]));
        Assert.Contains(OpenAiCompatibleModel.SubmitTool, Request(ActionCatalog.ForAgent));
    }
}

public class CodeFixesTests
{
    static readonly DateTime Start = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    const string Url = "https://github.com/example/shop/pull/9";

    sealed class World : IClock, IExecutionGate, IExecutionReader, IExecutionStore, IProposalReader, ICodeRepository, IIncidentReader, IDiagnosisReader, IRolloutReader
    {
        public DateTime UtcNow { get; set; } = Start;
        public bool Enabled = true;
        public Proposal? Proposal;
        public Execution? Execution;
        public Incident? Incident;
        public CodeBranch? Branch;
        public CheckResult Checks = new(CheckState.Pending, "");
        public PullRequest? Pr;
        public string? OpenedBody;
        public readonly List<Rollout> Rollouts = [];
        public readonly List<(string Parent, bool Create, IReadOnlyList<FileChange> Changes)> Commits = [];

        public bool IsConfigured { get; set; } = true;
        public Task<string> BaseShaAsync(CancellationToken ct) => Task.FromResult("base");
        public Task<CodeBranch?> BranchAsync(string branch, CancellationToken ct) => Task.FromResult(Branch);
        public Task<IReadOnlyDictionary<string, string>> FilesAsync(string sha, Func<string, bool> wanted, CancellationToken ct)
        {
            var files = new Dictionary<string, string>(SampleRepo.Files);
            if (sha != "base") foreach (var c in Commits.SelectMany(c => c.Changes)) files[c.Path] = c.Content;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(files.Where(f => wanted(f.Key)).ToDictionary());
        }
        public Task CommitAsync(string branch, string parentSha, bool createBranch, string message, IReadOnlyList<FileChange> changes, CancellationToken ct)
        {
            Commits.Add((parentSha, createBranch, changes));
            Branch = new CodeBranch("base", [.. Branch?.Commits ?? [], new BranchCommit($"c{Commits.Count}", message)]);
            return Task.CompletedTask;
        }
        public Task<CheckResult> ChecksAsync(string sha, CancellationToken ct) => Task.FromResult(Checks);
        public Task<PullRequest?> FindAsync(string branch, CancellationToken ct) => Task.FromResult(Pr);
        public Task<PullRequest> GetAsync(int number, CancellationToken ct) => Task.FromResult(Pr!);
        public Task<PullRequest> OpenAsync(string branch, string title, string body, CancellationToken ct)
        {
            OpenedBody = body;
            return Task.FromResult(Pr = new PullRequest(9, Url, PullRequestState.Open, null));
        }
        public Task<IReadOnlyList<Rollout>> RolloutsAsync(string @namespace, CancellationToken ct) => Task.FromResult<IReadOnlyList<Rollout>>(Rollouts);

        public Task<bool> IsExecutionEnabledAsync(CancellationToken ct) => Task.FromResult(Enabled);
        public Task<KillSwitchState> KillSwitchAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<Execution?> IExecutionReader.GetAsync(Guid proposalId, CancellationToken ct) => Task.FromResult(Execution);
        Task<IReadOnlyList<Execution>> IExecutionReader.OpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>([Execution!]);
        public Task<IReadOnlyList<Execution>> ToVerifyAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<IReadOnlyList<Execution>> IExecutionReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveAsync(Execution execution, string actor, CancellationToken ct)
        {
            Execution = execution;
            return Task.CompletedTask;
        }
        public Task<bool> SaveVerificationAsync(Execution execution, DateTime at, string actor, CancellationToken ct) => throw new NotSupportedException();
        Task<Proposal?> IProposalReader.GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Proposal);
        Task<IReadOnlyList<Proposal>> IProposalReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) => throw new NotSupportedException();
        Task<IReadOnlyList<Proposal>> IProposalReader.PendingAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<IReadOnlyList<ReapOps.Domain.Agent.Diagnosis>> IDiagnosisReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Agent.Diagnosis>>([]);
        Task<IReadOnlyList<Guid>> IDiagnosisReader.PendingAsync(int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Incident>> ActiveAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<Incident?> IIncidentReader.GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Incident);
        public Task<IReadOnlyList<IncidentSummary>> ListAsync(IncidentStatus? status, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();
    }

    readonly World _w = new();
    readonly ScriptedModel _model = new(ScriptedModel.Fix);
    readonly CodeFixes _fixes;

    public CodeFixesTests()
    {
        var monitoring = new MonitoringOptions { Services = [new() { Name = "shop-api", Namespace = "shop", Workload = "api" }] };
        _fixes = new(_w, new CodeFixAgent(_model, SampleRepo.Options), SampleRepo.Options, _w, _w, _w, _w, _w, _w, monitoring, _w, _w);
        _w.Incident = Incident.Open(Guid.NewGuid(), new Condition(new Fingerprint("shop-api", "slo", "availability"), Severity.Warning, "Errors", []), Start);
        var p = Proposal.Create(Guid.NewGuid(), _w.Incident.Id, null, ActionCatalog.CodeFix,
            new Dictionary<string, string> { ["summary"] = "the cart total divides by zero" }, "Ayse", ApprovalPolicy.Default, Start);
        p.Approve("Bora", p.Hash, Start);
        _w.Proposal = p;
        _w.Execution = new(p.Id, p.IncidentId, p.Hash, p.ActionId, null, null, ExecutionStatus.Created, CodeFixes.Accepted, null, Start, Start);
    }

    async Task<Execution> Run(double afterMinutes = 1)
    {
        _w.UtcNow += TimeSpan.FromMinutes(afterMinutes);
        await _fixes.RunAsync(CancellationToken.None);
        return _w.Execution!;
    }

    [Fact]
    public async Task A_pull_request_opens_only_after_ci_passed_and_is_applied_after_a_rollout()
    {
        var e = await Run();
        Assert.Equal((ExecutionStatus.Created, null), (e.Status, e.PullRequestUrl));
        Assert.Contains("attempt 1 of 3", e.Message);
        Assert.Equal(("base", true, 2), (_w.Commits[0].Parent, _w.Commits[0].Create, _w.Commits[0].Changes.Count));
        await Run();
        Assert.Null(_w.OpenedBody);

        _w.Checks = new(CheckState.Passed, "");
        e = await Run();
        Assert.Equal((ExecutionStatus.Created, Url), (e.Status, e.PullRequestUrl));
        Assert.Contains("A language model wrote it", _w.OpenedBody);
        Assert.Contains("divided by zero", _w.OpenedBody);
        Assert.DoesNotContain("Bora", _w.OpenedBody);
        Assert.Equal(e, await Run());

        _w.Pr = _w.Pr! with { State = PullRequestState.Merged, MergedAt = _w.UtcNow };
        _w.Rollouts.Add(new("api", 4, _w.UtcNow.AddMinutes(-9), ["api:1"], 2, 2, null, null));
        Assert.Contains("waiting for a new rollout", (await Run()).Message);
        _w.Rollouts.Add(new("api", 5, _w.UtcNow, ["api:1"], 2, 1, null, null));
        Assert.Equal(ExecutionStatus.Created, (await Run()).Status);
        _w.Rollouts[1] = _w.Rollouts[1] with { ReadyReplicas = 2 };
        Assert.Equal(ExecutionStatus.Applied, (await Run()).Status);
        Assert.Single(_w.Commits);
    }

    [Fact]
    public async Task Red_ci_is_repaired_a_limited_number_of_times()
    {
        await Run();
        _w.Checks = new(CheckState.Failed, "CartTests.Totals [FAIL]");
        var repair = new ScriptedModel([ScriptedModel.Call("edit_file", ("path", SampleRepo.Test), ("old_text", "void Totals()"), ("new_text", "void Sums()"))],
            [ScriptedModel.Call("submit_fix", ("title", "Correct the test"), ("explanation", "y"))]);
        var fixes = new CodeFixes(_w, new CodeFixAgent(repair, SampleRepo.Options), SampleRepo.Options, _w, _w, _w, _w, _w, _w, new MonitoringOptions(), _w, _w);
        await fixes.RunAsync(CancellationToken.None);
        Assert.Contains("attempt 2 of 3", _w.Execution!.Message);
        Assert.Contains("CartTests.Totals [FAIL]", repair.Requests[0].Transcript[0].Text);
        Assert.Equal(("c1", false), (_w.Commits[1].Parent, _w.Commits[1].Create));

        _w.Branch = new("base", [.. _w.Branch!.Commits, _w.Branch.Commits[1] with { Sha = "c3" }]);
        await fixes.RunAsync(CancellationToken.None);
        Assert.Equal((ExecutionStatus.Failed, 2), (_w.Execution!.Status, _w.Commits.Count));
        Assert.Contains("CI still fails after 3 attempts", _w.Execution.Message);
        Assert.Null(_w.OpenedBody);
    }

    [Fact]
    public async Task Commits_of_other_people_are_left_alone()
    {
        await Run();
        _w.Branch = new("base", [.. _w.Branch!.Commits, new("x", "My own work")]);
        _w.Checks = new(CheckState.Passed, "");
        var e = await Run();
        Assert.Equal((ExecutionStatus.Failed, 1), (e.Status, _w.Commits.Count));
        Assert.Contains("someone else pushed", e.Message);
    }

    [Fact]
    public async Task A_closed_pull_request_a_silent_ci_and_a_missing_rollout_end_the_execution()
    {
        await Run();
        Assert.Equal(ExecutionStatus.Created, (await Run(40)).Status);
        Assert.Contains("CI did not finish", (await Run(10)).Message);

        _w.Execution = _w.Execution! with { Status = ExecutionStatus.Created, PullRequestUrl = Url };
        _w.Pr = new(9, Url, PullRequestState.Merged, _w.UtcNow);
        Assert.Equal(ExecutionStatus.Created, (await Run(60 * 23)).Status);
        Assert.Equal(ExecutionStatus.Failed, (await Run(60 * 2)).Status);

        _w.Execution = _w.Execution! with { Status = ExecutionStatus.Created };
        _w.Pr = new(9, Url, PullRequestState.Closed, null);
        Assert.Equal(ExecutionStatus.Rejected, (await Run()).Status);
    }

    [Fact]
    public async Task The_kill_switch_stops_everything_and_a_broken_model_is_not_asked_forever()
    {
        _w.Enabled = false;
        await Run();
        Assert.Empty(_model.Requests);
        _w.Enabled = true;
        _model.Error = new InvalidOperationException("Model API returned 500");
        await Run();
        Assert.Equal(ExecutionStatus.Created, (await Run()).Status);
        var e = await Run();
        Assert.Equal((ExecutionStatus.Failed, 0), (e.Status, _w.Commits.Count));
        Assert.Contains("3 errors in a row", e.Message);
    }
}

public class GitHubCodeRepositoryTests
{
    sealed class FakeGitHub(Func<string, JsonObject?, (HttpStatusCode, string)> reply) : HttpMessageHandler
    {
        public readonly List<(string Call, JsonObject? Body)> Calls = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content is null ? null : JsonNode.Parse(await req.Content.ReadAsStringAsync(ct)) as JsonObject;
            var call = $"{req.Method} {req.RequestUri!.PathAndQuery}";
            Calls.Add((call, body));
            var (status, text) = reply(call, body);
            return new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    static GitHubRepository Repository(FakeGitHub github) => new("test-token", new GitOpsOptions { Repo = "example/shop", FilePath = "v.json" }, github);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_moves_only_its_own_branch_and_never_by_force(bool create)
    {
        var github = new FakeGitHub((call, _) => (HttpStatusCode.OK, call.EndsWith("/user", StringComparison.Ordinal) ? """{"id":42,"login":"example"}""" : """{"sha":"new1","tree":{"sha":"tree0"}}"""));
        await Repository(github).CommitAsync("reapops/p-0123456789ab", "base1", create, "Fix", [new("src/A.cs", "x")], CancellationToken.None);
        var tree = github.Calls.Single(c => c.Call.EndsWith("/git/trees", StringComparison.Ordinal)).Body!;
        Assert.Equal(("tree0", "src/A.cs"), (tree["base_tree"]!.GetValue<string>(), tree["tree"]![0]!["path"]!.GetValue<string>()));
        var (call, body) = github.Calls[^1];
        Assert.Equal(create ? "POST /repos/example/shop/git/refs" : "PATCH /repos/example/shop/git/refs/heads/reapops/p-0123456789ab", call);
        if (create) Assert.Equal("refs/heads/reapops/p-0123456789ab", body!["ref"]!.GetValue<string>());
        else Assert.False(body!["force"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("""[]""", CheckState.Pending)]
    [InlineData("""[{"id":1,"name":"a","status":"completed","conclusion":"success"},{"id":2,"name":"b","status":"in_progress","conclusion":null}]""", CheckState.Pending)]
    [InlineData("""[{"id":1,"name":"a","status":"completed","conclusion":"success"},{"id":2,"name":"b","status":"completed","conclusion":"skipped"}]""", CheckState.Passed)]
    [InlineData("""[{"id":1,"name":"a","status":"completed","conclusion":"success"},{"id":2,"name":"b","status":"completed","conclusion":"cancelled"}]""", CheckState.Failed)]
    public async Task Ci_is_green_only_when_every_check_finished_well(string runs, CheckState expected)
    {
        var github = new FakeGitHub((call, _) => call.Contains("/logs", StringComparison.Ordinal) ? (HttpStatusCode.Forbidden, "{}") : (HttpStatusCode.OK, $$"""{"check_runs":{{runs}}}"""));
        var result = await Repository(github).ChecksAsync("abc", CancellationToken.None);
        Assert.Equal(expected, result.State);
        if (expected == CheckState.Failed) Assert.Contains("could not be read: GitHub returned 403", result.Summary);
    }

    [Fact]
    public void A_build_log_is_reduced_to_its_failures()
    {
        var log = "2026-12-31T12:00:00.0000000Z restoring\n2026-12-31T12:00:01.0000000Z A.cs(3,5): error CS0103: no name\n2026-12-31T12:00:01.0000000Z A.cs(3,5): error CS0103: no name\n2026-12-31T12:00:02.0000000Z  T.Adds [FAIL]\n2026-12-31T12:00:02.0000000Z   Expected: 1\n";
        Assert.Equal("A.cs(3,5): error CS0103: no name\n T.Adds [FAIL]\n  Expected: 1", GitHubRepository.FailureLines(log));
        Assert.Equal("only this", GitHubRepository.FailureLines("only this"));
    }

    [Fact]
    public async Task Only_wanted_files_are_read_from_the_archive()
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionMode.Compress, true))
        using (var tar = new TarWriter(gzip))
            foreach (var (path, content) in SampleRepo.Files)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"example-shop-abc/{path}") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        stream.Position = 0;
        var files = await GitHubRepository.ReadArchiveAsync(stream, SampleRepo.Options.Policy().CanRead, CancellationToken.None);
        Assert.Equal([SampleRepo.Code, "src/Shop/Migrations/One.cs", SampleRepo.Test], files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(SampleRepo.Files[SampleRepo.Code], files[SampleRepo.Code]);
    }
}
