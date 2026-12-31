using Microsoft.Extensions.Configuration;
using NetArchTest.Rules;
using ReapOps.Api;
using ReapOps.Application.Approvals;
using ReapOps.Application.Diagnosis;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;
using ReapOps.Infrastructure.Persistence;

namespace ReapOps.UnitTests;

public class ProposalTests
{
    static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    static readonly Guid IncidentId = Guid.Parse("0193a000-0000-7000-8000-000000000001");

    static Dictionary<string, string> Replicas(string max = "12") => new() { ["workload"] = "api", ["max_replicas"] = max, ["hours"] = "2" };

    static Proposal Create(string action = "raise_max_replicas", Dictionary<string, string>? parameters = null, ApprovalPolicy? policy = null) =>
        Proposal.Create(Guid.NewGuid(), IncidentId, null, action, parameters ?? Replicas(), "Ayse", policy ?? ApprovalPolicy.Default, Now);

    static ApprovalPolicy TwoForHigh => new(new Dictionary<Risk, int> { [Risk.High] = 2 }, new Dictionary<string, TimeSpan>(), TimeSpan.FromMinutes(30));

    [Fact]
    public void The_hash_ignores_parameter_order_and_changes_with_any_parameter()
    {
        var a = Proposal.ComputeHash(IncidentId, "raise_max_replicas", Replicas());
        var reordered = new Dictionary<string, string> { ["hours"] = "2", ["max_replicas"] = "12", ["workload"] = "api" };
        Assert.Equal(a, Proposal.ComputeHash(IncidentId, "raise_max_replicas", reordered));
        Assert.Equal(64, a.Length);
        Assert.NotEqual(a, Proposal.ComputeHash(IncidentId, "raise_max_replicas", Replicas("13")));
        Assert.NotEqual(a, Proposal.ComputeHash(Guid.NewGuid(), "raise_max_replicas", Replicas()));
        Assert.NotEqual(a, Proposal.ComputeHash(IncidentId, "raise_max_replicas", new Dictionary<string, string>(Replicas()) { ["commit_sha"] = "abc123" }));
    }

    [Theory]
    [InlineData("a", "b|c", "a|b", "c")]
    [InlineData("a", "1:b", "a|1:b", "")]
    [InlineData("a=b", "c", "a", "b=c")]
    public void Separators_inside_values_cannot_collide(string k1, string v1, string k2, string v2) =>
        Assert.NotEqual(
            Proposal.ComputeHash(IncidentId, "x", new Dictionary<string, string> { [k1] = v1 }),
            Proposal.ComputeHash(IncidentId, "x", new Dictionary<string, string> { [k2] = v2 }));

    [Fact]
    public void Two_parameters_cannot_collide_with_one()
    {
        var two = Proposal.ComputeHash(IncidentId, "x", new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var one = Proposal.ComputeHash(IncidentId, "x", new Dictionary<string, string> { ["a"] = "1|1:b|1:2" });
        Assert.NotEqual(two, one);
    }

    [Theory]
    [InlineData("observe")]
    [InlineData("restart_database")]
    public void Only_catalog_actions_other_than_observe_can_be_proposed(string action) =>
        Assert.Throws<DomainException>(() => Create(action, []));

    [Fact]
    public void The_parameter_set_must_match_the_catalog()
    {
        Assert.Equal("proposal.parameters", Assert.Throws<DomainException>(() => Create(parameters: new() { ["workload"] = "api", ["hours"] = "2" })).Code);
        Assert.Equal("proposal.parameters", Assert.Throws<DomainException>(() => Create(parameters: new(Replicas()) { ["nodes"] = "50" })).Code);
        Assert.Equal("proposal.parameters", Assert.Throws<DomainException>(() => Create(parameters: new(Replicas()) { ["hours"] = " " })).Code);
        var p = Create(parameters: new(Replicas()) { ["image_digest"] = "sha256:abc" });
        Assert.Equal(Proposal.ComputeHash(IncidentId, "raise_max_replicas", p.Parameters), p.Hash);
    }

    [Fact]
    public void Risk_approvals_and_expiry_come_from_the_policy()
    {
        var p = Create();
        Assert.Equal((Risk.Medium, 1, Now.AddMinutes(30), ProposalStatus.Pending), (p.Risk, p.RequiredApprovals, p.ExpiresAt, p.Status));
        var fix = Create("code_fix", new() { ["summary"] = "guard the null cursor" }, TwoForHigh);
        Assert.Equal(2, fix.RequiredApprovals);
        Assert.Equal(Now.AddMinutes(30), fix.ExpiresAt);
        Assert.Equal(Now.AddHours(24), Create("code_fix", new() { ["summary"] = "x" }).ExpiresAt);
    }

    [Fact]
    public void A_wrong_hash_is_refused()
    {
        var p = Create();
        var stale = Proposal.ComputeHash(IncidentId, "raise_max_replicas", Replicas("16"));
        Assert.Equal("proposal.hash", Assert.Throws<DomainException>(() => p.Approve("Bora", stale, Now)).Code);
        Assert.Equal("proposal.hash", Assert.Throws<DomainException>(() => p.Reject("Bora", "", "no", Now)).Code);
        Assert.Empty(p.Approvals);
        Assert.Equal(ProposalStatus.Pending, p.Status);
    }

    [Fact]
    public void One_approval_approves_by_default()
    {
        var p = Create();
        p.Approve("Bora", p.Hash.ToUpperInvariant(), Now.AddMinutes(1));
        Assert.Equal(ProposalStatus.Approved, p.Status);
        Assert.Equal("proposal.closed", Assert.Throws<DomainException>(() => p.Approve("Cem", p.Hash, Now.AddMinutes(2))).Code);
    }

    [Fact]
    public void Two_approvals_need_two_different_operators()
    {
        var p = Create("code_fix", new() { ["summary"] = "x" }, TwoForHigh);
        p.Approve("Bora", p.Hash, Now.AddMinutes(1));
        Assert.Equal(ProposalStatus.Pending, p.Status);
        Assert.Equal("proposal.already_approved", Assert.Throws<DomainException>(() => p.Approve(" bora ", p.Hash, Now.AddMinutes(2))).Code);
        p.Approve("Cem", p.Hash, Now.AddMinutes(3));
        Assert.Equal(ProposalStatus.Approved, p.Status);
        Assert.Equal(["Bora", "Cem"], p.Approvals.Select(a => a.By));
        Assert.Equal(2, p.DomainEvents.OfType<ProposalApproved>().Count());
    }

    [Fact]
    public void Rejecting_needs_a_reason()
    {
        var p = Create();
        Assert.Equal("proposal.reason", Assert.Throws<DomainException>(() => p.Reject("Bora", p.Hash, "  ", Now)).Code);
        p.Reject("Bora", p.Hash, "bots, not customers", Now);
        Assert.Equal((ProposalStatus.Rejected, "Bora", "bots, not customers"), (p.Status, p.ClosedBy, p.CloseReason));
    }

    [Fact]
    public void Proposals_expire_at_the_deadline_and_expiry_is_idempotent()
    {
        var p = Create();
        Assert.False(p.Expire(Now.AddMinutes(29), false));
        Assert.Equal("proposal.expired", Assert.Throws<DomainException>(() => p.Approve("Bora", p.Hash, Now.AddMinutes(30))).Code);
        Assert.True(p.Expire(Now.AddMinutes(30), false));
        Assert.False(p.Expire(Now.AddMinutes(31), false));
        Assert.Equal(ProposalStatus.Expired, p.Status);
        Assert.Single(p.DomainEvents.OfType<ProposalExpired>());
    }

    [Fact]
    public void A_resolved_incident_expires_its_pending_proposals_only()
    {
        var pending = Create();
        Assert.True(pending.Expire(Now.AddMinutes(1), true));
        Assert.Equal("the incident was resolved", pending.CloseReason);
        var approved = Create();
        approved.Approve("Bora", approved.Hash, Now);
        Assert.False(approved.Expire(Now.AddMinutes(1), true));
        Assert.Equal(ProposalStatus.Approved, approved.Status);
    }

    [Fact]
    public void Approval_options_build_the_policy()
    {
        var policy = new ApprovalOptions { Approvals = new() { ["high"] = 2, ["bogus"] = 5 }, DefaultExpiryMinutes = 15 }.Policy();
        Assert.Equal((1, 1, 2), (policy.RequiredApprovals(Risk.Low), policy.RequiredApprovals(Risk.Medium), policy.RequiredApprovals(Risk.High)));
        Assert.Equal((TimeSpan.FromMinutes(15), TimeSpan.FromHours(24)), (policy.ExpiryFor("raise_max_replicas"), policy.ExpiryFor("code_fix")));
    }
}

public class ApprovalUseCaseTests
{
    static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    sealed class Clock : IClock
    {
        public DateTime UtcNow { get; set; } = Now;
    }

    sealed class Incidents : IIncidentReader
    {
        public readonly Dictionary<Guid, Incident> All = [];
        public Task<IReadOnlyList<Incident>> ActiveAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Incident?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(All.GetValueOrDefault(id));
        public Task<IReadOnlyList<IncidentSummary>> ListAsync(IncidentStatus? status, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();
    }

    sealed class Diagnoses : IDiagnosisReader
    {
        public Task<IReadOnlyList<Diagnosis>> ForIncidentAsync(Guid incidentId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Diagnosis>>([]);
        public Task<IReadOnlyList<Guid>> PendingAsync(int limit, CancellationToken ct) => throw new NotSupportedException();
    }

    sealed class Proposals : IProposalReader, IProposalStore
    {
        public readonly Dictionary<Guid, Proposal> All = [];
        public int Saves;
        public Task<Proposal?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(All.GetValueOrDefault(id));
        public Task<IReadOnlyList<Proposal>> ForIncidentAsync(Guid incidentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Proposal>>(All.Values.Where(p => p.IncidentId == incidentId).ToList());
        public Task<IReadOnlyList<Proposal>> PendingAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Proposal>>(All.Values.Where(p => p.Status == ProposalStatus.Pending).ToList());

        public Task SaveAsync(Proposal proposal, CancellationToken ct)
        {
            All[proposal.Id] = proposal;
            Saves++;
            return Task.CompletedTask;
        }
    }

    sealed class Notifier : INotifier
    {
        public readonly List<Notification> Sent = [];

        public Task NotifyAsync(Notification notification, CancellationToken ct)
        {
            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }

    sealed class Gate : IExecutionGateStore
    {
        public readonly List<(bool Enabled, string By, string Reason)> Changes = [];

        public Task SetExecutionEnabledAsync(bool enabled, string by, string reason, DateTime at, CancellationToken ct)
        {
            Changes.Add((enabled, by, reason));
            return Task.CompletedTask;
        }
    }

    readonly Clock _clock = new();
    readonly Incidents _incidents = new();
    readonly Proposals _proposals = new();
    readonly Notifier _notifier = new();
    readonly Incident _incident;

    public ApprovalUseCaseTests()
    {
        _incident = Incident.Open(Guid.NewGuid(), new Condition(new Fingerprint("shop", "slo_burn:availability", "availability"), Severity.Critical,
            "shop availability burning", [new Evidence("Burn rate over 1h", "16x", "errors[1h]")]), Now.AddMinutes(-10));
        _incidents.All[_incident.Id] = _incident;
    }

    CreateProposal Creator(ApprovalOptions? options = null) =>
        new(_incidents, new Diagnoses(), _proposals, _proposals, _notifier, _clock, options ?? new ApprovalOptions { ConsoleUrl = "http://ops.example.test" },
            new ReapOps.Application.Capacity.CapacityOptions { Namespaces = ["shop"], HardCaps = new() { ["shop/api"] = 16, ["shop/worker"] = 4 } });

    sealed class OneHpa : ReapOps.Application.Capacity.ICapacityReader
    {
        public Task<IReadOnlyList<ReapOps.Domain.Capacity.CapacityOverride>> OverridesAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Capacity.CapacityOverride>>([]);
        public Task<ReapOps.Domain.Capacity.HpaState?> HpaAsync(string @namespace, string name, CancellationToken ct) =>
            Task.FromResult<ReapOps.Domain.Capacity.HpaState?>(new(@namespace, name, 4, null, null, "api"));
        public Task<ReapOps.Domain.Capacity.CapacityOverride?> OverrideAsync(string @namespace, string name, CancellationToken ct) =>
            Task.FromResult<ReapOps.Domain.Capacity.CapacityOverride?>(null);
    }

    sealed class FullNode : ReapOps.Application.Nodes.INodeReader
    {
        public Task<IReadOnlyList<ReapOps.Domain.Nodes.NodeState>> NodesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ReapOps.Domain.Nodes.NodeState>>(
            [new("n1", new Dictionary<string, string> { ["Ready"] = "True" }, new(4000, 4L << 30), new(4000, 4L << 30), "v1", "os", "k", [], false)]);
        public Task<IReadOnlyList<ReapOps.Domain.Nodes.PodPlacement>> PlacementsAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Nodes.PodPlacement>>([new(@namespace, "api-1", "api", "n1", "Running", new(500, 1L << 30), null)]);
    }

    sealed class NoMetrics : IMetricsReader
    {
        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct) => Task.FromResult<double?>(null);
        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) => Task.FromResult<IReadOnlyList<Sample>>([]);
        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MetricSeries>>([]);
    }

    [Fact]
    public async Task A_capacity_raise_without_room_on_the_nodes_is_created_with_a_warning()
    {
        var monitoring = new ReapOps.Application.Detection.MonitoringOptions { Services = [new() { Name = "shop-api", Namespace = "shop" }] };
        var creator = new CreateProposal(_incidents, new Diagnoses(), _proposals, _proposals, _notifier, _clock, new ApprovalOptions(),
            new ReapOps.Application.Capacity.CapacityOptions { Namespaces = ["shop"], HardCaps = new() { ["shop/api"] = 16 } }, new OneHpa(),
            new ReapOps.Application.Capacity.NodeRoomCheck(new ReapOps.Application.Nodes.NodeQueries(new FullNode(), new NoMetrics(), monitoring)));
        var created = await creator.RunAsync(_incident.Id, new ProposalRequest(null, "raise_max_replicas",
            new Dictionary<string, string> { ["workload"] = "api", ["max_replicas"] = "8", ["hours"] = "2" }), "Ayse", CancellationToken.None);
        Assert.NotNull(created);
        Assert.StartsWith("not enough room on the nodes", created.Warning);
        Assert.Contains("4 extra replicas", created.Warning);
        Assert.Single(_proposals.All);
    }

    [Theory]
    [InlineData("api", "12", "2", null)]
    [InlineData("shop/api", "16", "24", null)]
    [InlineData("checkout", "4", "2", "is not an autoscaler with a configured hard cap")]
    [InlineData("api", "17", "2", "above the hard cap 16 for shop/api")]
    [InlineData("api", "12", "25", "more than the maximum of 24")]
    [InlineData("api", "12", "0", "greater than 0")]
    [InlineData("api", "many", "2", "whole number")]
    public async Task Capacity_raises_are_checked_against_the_hard_caps_when_proposed(string workload, string max, string hours, string? error)
    {
        var run = () => Creator().RunAsync(_incident.Id, new ProposalRequest(null, "raise_max_replicas",
            new Dictionary<string, string> { ["workload"] = workload, ["max_replicas"] = max, ["hours"] = hours }), "Ayse", CancellationToken.None);
        if (error is null)
        {
            Assert.NotNull(await run());
            return;
        }
        var ex = await Assert.ThrowsAsync<DomainException>(run);
        Assert.Equal(("proposal.parameters", true), (ex.Code, ex.Message.Contains(error, StringComparison.Ordinal)));
        Assert.Empty(_proposals.All);
    }

    Task<CreatedProposal?> CreateCodeFix(ApprovalOptions? options = null, string summary = "fix") =>
        Creator(options).RunAsync(_incident.Id, new ProposalRequest(null, "code_fix", new Dictionary<string, string> { ["summary"] = summary }), "Ayse", CancellationToken.None);

    [Fact]
    public async Task The_proposal_email_links_to_the_incident_and_never_to_an_approve_url()
    {
        var created = await CreateCodeFix();
        var mail = Assert.Single(_notifier.Sent);
        Assert.Contains($"http://ops.example.test/#/incidents/{_incident.Id}", mail.Body);
        Assert.DoesNotContain("/approve", mail.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/approve", mail.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(created!.Proposal.Hash[..12], mail.Body);
        Assert.DoesNotContain(created.Proposal.Hash, mail.Body);
    }

    [Fact]
    public async Task The_same_proposal_cannot_wait_twice()
    {
        var first = (await CreateCodeFix())!.Proposal;
        Assert.Equal("proposal.duplicate", (await Assert.ThrowsAsync<DomainException>(() => CreateCodeFix())).Code);
        await new RejectProposal(_proposals, _proposals, _incidents, _clock).RunAsync(first.Id, "Bora", first.Hash, "not now", CancellationToken.None);
        Assert.NotNull(await CreateCodeFix());
        Assert.Equal(2, _proposals.All.Count);
    }

    [Fact]
    public async Task Nothing_can_be_proposed_for_a_resolved_or_missing_incident()
    {
        _incident.Resolve("Ayse", Now);
        Assert.Equal("proposal.incident_resolved", (await Assert.ThrowsAsync<DomainException>(() => CreateCodeFix())).Code);
        Assert.Null(await Creator().RunAsync(Guid.NewGuid(), new ProposalRequest(null, "code_fix", new Dictionary<string, string> { ["summary"] = "x" }),
            "Ayse", CancellationToken.None));
        Assert.Empty(_proposals.All);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(1, true, true)]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    public async Task The_approval_matrix_requires_named_accounts_for_more_than_one_approval(int required, bool named, bool approved)
    {
        var options = new ApprovalOptions { Approvals = new() { ["high"] = required } };
        var p = (await CreateCodeFix(options))!.Proposal;
        var approve = new ApproveProposal(_proposals, _proposals, _incidents, _clock);
        try
        {
            await approve.RunAsync(p.Id, new Approver("Bora", named), p.Hash, CancellationToken.None);
            if (required == 2) await approve.RunAsync(p.Id, new Approver("Cem", named), p.Hash, CancellationToken.None);
        }
        catch (DomainException ex)
        {
            Assert.Equal("approval.named_accounts_required", ex.Code);
        }
        Assert.Equal(approved ? ProposalStatus.Approved : ProposalStatus.Pending, _proposals.All[p.Id].Status);
    }

    [Fact]
    public async Task Approving_after_the_incident_resolved_expires_the_proposal()
    {
        var p = (await CreateCodeFix())!.Proposal;
        _incident.Resolve("Ayse", Now);
        var approve = new ApproveProposal(_proposals, _proposals, _incidents, _clock);
        Assert.Equal("proposal.incident_resolved",
            (await Assert.ThrowsAsync<DomainException>(() => approve.RunAsync(p.Id, new Approver("Bora", true), p.Hash, CancellationToken.None))).Code);
        Assert.Equal(ProposalStatus.Expired, _proposals.All[p.Id].Status);
    }

    [Fact]
    public async Task The_expiry_run_expires_overdue_proposals_and_those_of_resolved_incidents()
    {
        var overdue = (await CreateCodeFix(new ApprovalOptions { ExpiryMinutes = new() { ["code_fix"] = 10 } }))!.Proposal;
        _clock.UtcNow = Now.AddMinutes(5);
        var fresh = (await CreateCodeFix(summary: "another fix"))!.Proposal;
        var expire = new ExpireProposals(_proposals, _proposals, _incidents, _clock);
        _clock.UtcNow = Now.AddMinutes(11);
        Assert.Equal(1, await expire.RunAsync(CancellationToken.None));
        Assert.Equal((ProposalStatus.Expired, ProposalStatus.Pending), (overdue.Status, fresh.Status));
        _incident.Resolve("Ayse", _clock.UtcNow);
        Assert.Equal(1, await expire.RunAsync(CancellationToken.None));
        Assert.Equal(ProposalStatus.Expired, fresh.Status);
        Assert.Equal(0, await expire.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_kill_switch_needs_a_reason_and_records_who_changed_it()
    {
        var gate = new Gate();
        var set = new SetKillSwitch(gate, _clock);
        Assert.Equal("kill_switch.reason", (await Assert.ThrowsAsync<DomainException>(() => set.RunAsync(false, "Ayse", " ", CancellationToken.None))).Code);
        await set.RunAsync(false, " Ayse ", "bad canary", CancellationToken.None);
        Assert.Equal((false, "Ayse", "bad canary"), Assert.Single(gate.Changes));

        var audit = SettingsRepository.KillSwitchAudit(true, false, "Ayse", "bad canary", Now);
        Assert.Equal(("kill_switch.engaged", "Ayse", "bad canary", "setting", "execution_enabled"), (audit.Action, audit.Actor, audit.Reason, audit.TargetType, audit.TargetId));
        Assert.Contains("\"to\":\"false\"", audit.Details);
    }

    [Fact]
    public void Every_proposal_transition_and_operator_incident_change_is_audited()
    {
        var p = Proposal.Create(Guid.NewGuid(), _incident.Id, null, "tighten_rate_limit",
            new Dictionary<string, string> { ["routes"] = "/api/v1/search", ["requests_per_minute"] = "60" }, "Ayse", ApprovalPolicy.Default, Now);
        p.Approve("Bora", p.Hash, Now);
        var audit = p.DomainEvents.Select(e => ProposalRepository.Describe(p, e)).ToList();
        Assert.Equal(["proposal.created", "proposal.approved"], audit.Select(a => a.Action));
        Assert.All(audit, a => Assert.Equal(p.Hash, a.ProposalHash));
        Assert.Equal(["Ayse", "Bora"], audit.Select(a => a.Actor));

        var rejected = Proposal.Create(Guid.NewGuid(), _incident.Id, null, "enable_challenge", new Dictionary<string, string> { ["routes"] = "/" }, "Ayse",
            ApprovalPolicy.Default, Now);
        rejected.Reject("Bora", rejected.Hash, "too broad", Now);
        Assert.Equal("too broad", ProposalRepository.Describe(rejected, rejected.DomainEvents[^1]).Reason);

        _incident.Acknowledge("Ayse", Now);
        _incident.Resolve("Bora", Now);
        var incidentAudit = _incident.DomainEvents.Select(e => IncidentRepository.Audit(_incident.Id, e)).OfType<AuditRecord>().ToList();
        Assert.Equal([("incident.acknowledged", "Ayse"), ("incident.resolved", "Bora")], incidentAudit.Select(a => (a.Action, a.Actor)));
    }
}

public class OperatorAccountTests
{
    static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    static OperatorSessions Sessions(bool accounts, bool shared = true)
    {
        var values = new Dictionary<string, string?> { ["Console:SigningKey"] = "test-signing-key-0123456789" };
        if (shared) values["Console:Password"] = "shared secret";
        if (accounts)
        {
            values["Console:Operators:0:Name"] = "Ayse";
            values["Console:Operators:0:PasswordHash"] = PasswordHasher.Hash("ayse long password", 1000);
            values["Console:Operators:1:Name"] = "Bora";
            values["Console:Operators:1:PasswordHash"] = "not-a-hash";
        }
        return new OperatorSessions(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Fact]
    public void Pbkdf2_hashes_verify_the_right_password_only()
    {
        var hash = PasswordHasher.Hash("correct horse battery", 1000);
        Assert.StartsWith("pbkdf2-sha256$1000$", hash);
        Assert.True(PasswordHasher.Verify("correct horse battery", hash));
        Assert.False(PasswordHasher.Verify("correct horse batterz", hash));
        Assert.NotEqual(hash, PasswordHasher.Hash("correct horse battery", 1000));
        Assert.False(PasswordHasher.Verify("x", "pbkdf2-sha256$abc$AAAA$AAAA"));
        Assert.False(PasswordHasher.Verify("x", "md5$1$AAAA$AAAA"));
    }

    [Fact]
    public void Named_accounts_replace_the_shared_password()
    {
        var sessions = Sessions(accounts: true);
        Assert.True(sessions.NamedAccounts);
        Assert.Equal(new Operator("Ayse", true), sessions.Login("ayse", "ayse long password"));
        Assert.Null(sessions.Login("Ayse", "shared secret"));
        Assert.Null(sessions.Login("Mallory", "shared secret"));
        Assert.Null(sessions.Login("Bora", "not-a-hash"));
        Assert.False(sessions.CheckPassword("shared secret"));
    }

    [Fact]
    public void The_shared_password_still_works_without_accounts_but_is_not_a_named_identity()
    {
        var sessions = Sessions(accounts: false);
        Assert.Equal(new Operator("Anyone", false), sessions.Login("Anyone", "shared secret"));
        Assert.Null(sessions.Login("Anyone", "wrong"));
    }

    [Fact]
    public void Shared_login_cookies_are_refused_once_accounts_exist()
    {
        var cookie = Sessions(accounts: false).Issue(new Operator("Ayse", false), Now);
        var withAccounts = Sessions(accounts: true);
        Assert.Null(withAccounts.Read(cookie, Now));
        var named = withAccounts.Issue(new Operator("Ayse", true), Now);
        Assert.Equal(new Operator("Ayse", true), withAccounts.Read(named, Now.AddHours(1)));
        Assert.Null(Sessions(accounts: false).Read(named, Now));
    }

    [Fact]
    public async Task Login_attempts_are_limited_per_name_and_hashing_is_bounded()
    {
        using var throttle = new LoginThrottle();
        for (var i = 0; i < LoginThrottle.AttemptsPerName; i++)
            Assert.True(throttle.AttemptForName(i % 2 == 0 ? "Ayse" : " ayse ").IsAcquired);
        using var refused = throttle.AttemptForName("AYSE");
        Assert.False(refused.IsAcquired);
        Assert.InRange(LoginThrottle.RetryAfterSeconds(refused), 1, 60);
        Assert.True(throttle.AttemptForName("Bora").IsAcquired);

        var held = new List<System.Threading.RateLimiting.RateLimitLease>();
        for (var i = 0; i < LoginThrottle.ConcurrentHashes; i++) held.Add(await throttle.HashingAsync(CancellationToken.None));
        Assert.All(held, l => Assert.True(l.IsAcquired));
        var queued = Enumerable.Range(0, LoginThrottle.HashQueue).Select(_ => throttle.HashingAsync(CancellationToken.None).AsTask()).ToList();
        using var overflow = await throttle.HashingAsync(CancellationToken.None);
        Assert.False(overflow.IsAcquired);
        Assert.All(queued, t => Assert.False(t.IsCompleted));
        held.ForEach(l => l.Dispose());
        foreach (var t in queued) using (var lease = await t) Assert.True(lease.IsAcquired);
    }

    [Fact]
    public void Some_way_to_sign_in_must_be_configured() =>
        Assert.Throws<InvalidOperationException>(() => Sessions(accounts: false, shared: false));
}

public class ApprovalArchitectureTests
{
    [Fact]
    public void The_diagnosis_path_cannot_create_or_decide_proposals() =>
        Assert.True(Types.InAssembly(typeof(DiagnoseIncident).Assembly).That().ResideInNamespace("ReapOps.Application.Diagnosis")
            .ShouldNot().HaveDependencyOnAny("ReapOps.Application.Approvals", "ReapOps.Domain.Approvals").GetResult().IsSuccessful);

    [Fact]
    public void Proposal_responses_carry_snake_case_enums()
    {
        var p = Proposal.Create(Guid.NewGuid(), Guid.NewGuid(), null, "enable_challenge", new Dictionary<string, string> { ["routes"] = "/" }, "Ayse",
            ApprovalPolicy.Default, DateTime.UnixEpoch);
        var json = System.Text.Json.JsonSerializer.Serialize(ProposalView.From(p, false), ApiJsonContext.Default.ProposalView);
        Assert.Contains("\"risk\":\"medium\"", json);
        Assert.Contains("\"status\":\"pending\"", json);
        Assert.Contains("\"required_approvals\":1", json);
        Assert.Contains("\"blocked\":null", json);
    }
}
