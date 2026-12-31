using NetArchTest.Rules;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;

namespace ReapOps.UnitTests;

public class VerificationRuleTests
{
    static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    static readonly ExecutionVerification V = ExecutionVerification.Start(Start, TimeSpan.FromMinutes(15), null)!;
    const string Own = "shop-api/autoscaler_at_max/api";

    static DateTime At(double minutes) => Start.AddMinutes(minutes);

    static SignalReading Reading(double? cleared = null, double? resolved = null, double[]? escalated = null, OtherIncident[]? others = null, RecentBurn? burn = null) =>
        new(Own, cleared is { } c ? At(c) : null, resolved is { } r ? At(r) : null, (escalated ?? []).Select(At).ToList(), others ?? [], burn);

    static OtherIncident Other(string kind, double opened, double? resolved = null, string? fingerprint = null) =>
        new(fingerprint ?? $"shop-api/{kind}/x", kind, kind, At(opened), resolved is { } r ? At(r) : null);

    static VerificationStatus? Judge(SignalReading r, double now = 15) => VerificationRules.Judge(V, r, At(now))?.Status;

    static RecentBurn Burn(double? rate) => new(rate, 3, TimeSpan.FromMinutes(5));

    [Fact]
    public void The_window_never_outlives_the_change()
    {
        Assert.Equal(At(15), V.EndsAt);
        Assert.Equal(At(6), ExecutionVerification.Start(Start, TimeSpan.FromMinutes(15), At(6))!.EndsAt);
        Assert.Null(ExecutionVerification.Start(Start, TimeSpan.FromMinutes(15), Start));
    }

    [Fact]
    public void Nothing_is_decided_before_the_window_ends_unless_it_gets_worse()
    {
        Assert.Null(Judge(Reading(cleared: 1), 14.9));
        Assert.Null(Judge(Reading(escalated: [2]), 4));
        Assert.Equal(VerificationStatus.Worse, Judge(Reading(escalated: [4]), 4));
        Assert.Equal(VerificationStatus.Worse, Judge(Reading(others: [Other("crash_loop", 4)]), 5));
    }

    [Fact]
    public void Problems_from_the_settling_period_count_only_when_they_last()
    {
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(cleared: 5, others: [Other("restarts", 1, 8)])));
        Assert.Equal(VerificationStatus.Worse, Judge(Reading(cleared: 5, others: [Other("restarts", 1)])));
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(cleared: 5, escalated: [-3], others: [Other("restarts", -3)])));
    }

    [Fact]
    public void An_anomaly_on_the_service_is_not_a_regression() =>
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(cleared: 5, others: [Other("anomaly:request-rate", 6)])));

    [Fact]
    public void A_condition_must_stay_clear_for_the_last_third()
    {
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(cleared: 10)));
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(cleared: 11)));
        Assert.Equal(VerificationStatus.NotImproved, Judge(Reading()));
    }

    [Fact]
    public void A_condition_that_was_gone_before_the_change_proves_nothing()
    {
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(cleared: -68)));
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(resolved: -5)));
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(cleared: -5, burn: Burn(0.4))));
        Assert.Equal(VerificationStatus.NotImproved, Judge(Reading(cleared: -5, others: [Other("autoscaler_at_max", 6, fingerprint: Own)])));
        Assert.Equal(VerificationStatus.Worse, Judge(Reading(cleared: -5, escalated: [6])));
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(cleared: 0)));
    }

    [Fact]
    public void A_burning_slo_is_judged_by_its_recent_burn_rate()
    {
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(burn: Burn(0.4))));
        Assert.Equal(VerificationStatus.NotImproved, Judge(Reading(burn: Burn(3))));
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(burn: Burn(null))));
    }

    [Fact]
    public void Unreadable_signals_are_inconclusive()
    {
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(others: [Other("signal_unavailable", 5)])));
        Assert.Equal(VerificationStatus.NotImproved, Judge(Reading(others: [Other("signal_unavailable", 2, 6)])));
    }

    [Fact]
    public void An_incident_resolved_by_hand_is_verified_only_when_the_condition_stays_away()
    {
        Assert.Equal(VerificationStatus.Verified, Judge(Reading(resolved: 5)));
        Assert.Equal(VerificationStatus.Inconclusive, Judge(Reading(resolved: 12)));
        Assert.Equal(VerificationStatus.NotImproved, Judge(Reading(resolved: 5, others: [Other("autoscaler_at_max", 6, fingerprint: Own)])));
    }

    [Fact]
    public void Status_names_round_trip()
    {
        foreach (var s in Enum.GetValues<VerificationStatus>()) Assert.Equal(s, ExecutionVerification.Parse(ExecutionVerification.Name(s)));
    }
}

public class VerifyExecutionsTests
{
    static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    const string Override = "shop/p-0123456789ab";

    sealed class World : IClock, IExecutionReader, IExecutionStore, IIncidentReader, IMetricsReader, IProposalReader, IProposalStore, INotifier
    {
        public DateTime UtcNow { get; set; } = Start;
        public Execution Execution = null!;
        public Incident Incident = null!;
        public double? Ratio;
        public bool MetricsDown;
        public readonly List<(string Query, DateTime? At)> Queries = [];
        public readonly List<VerificationStatus> Saves = [];
        public readonly List<Proposal> Proposals = [];
        public readonly List<Notification> Sent = [];

        public Task<IReadOnlyList<Execution>> ToVerifyAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>(
            Execution.Verification is { IsDecided: false } || (Execution.Verification is null && Execution.Status == ExecutionStatus.Applied) ? [Execution] : []);
        public Task<bool> SaveVerificationAsync(Execution execution, DateTime at, string actor, CancellationToken ct)
        {
            Assert.Equal(Proposal.Verifier, actor);
            Execution = execution;
            Saves.Add(execution.Verification!.Status);
            return Task.FromResult(true);
        }
        public Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<Execution?> IExecutionReader.GetAsync(Guid proposalId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Execution>> OpenAsync(CancellationToken ct) => throw new NotSupportedException();
        Task<IReadOnlyList<Execution>> IExecutionReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveAsync(Execution execution, string actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<Incident?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult<Incident?>(Incident);
        public Task<IReadOnlyList<Incident>> ActiveAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<IncidentSummary>> ListAsync(IncidentStatus? status, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IncidentSummary>>([new(Incident.Id, Incident.Fingerprint.ToString(), Incident.Fingerprint.Service, Incident.Title,
                Incident.Severity, Incident.Status, Incident.OpenedAt, Incident.LastSeenAt, Incident.ResolvedAt)]);
        public Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct) => Task.FromResult<IReadOnlyList<TimelineEntry>>([]);
        public Task<IReadOnlyList<MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct)
        {
            if (MetricsDown) throw new HttpRequestException("connection refused");
            Queries.Add((query, at));
            return Task.FromResult(Ratio);
        }
        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) =>
            throw new NotSupportedException();

        Task<Proposal?> IProposalReader.GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        Task<IReadOnlyList<Proposal>> IProposalReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Proposal>>(Proposals);
        public Task<IReadOnlyList<Proposal>> PendingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SaveAsync(Proposal proposal, CancellationToken ct)
        {
            Proposals.Add(proposal);
            return Task.CompletedTask;
        }

        public Task NotifyAsync(Notification notification, CancellationToken ct)
        {
            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }

    readonly World _w = new();
    readonly VerifyExecutions _verify;

    public VerifyExecutionsTests()
    {
        var monitoring = new MonitoringOptions
        {
            Services = [new MonitoredService { Name = "shop-api", Slos = [new SloDefinition { Name = "availability", Objective = 0.99, ErrorRatioQuery = "errors[{window}]" }] }],
        };
        _verify = new VerifyExecutions(_w, _w, _w, _w, _w, _w, _w, _w, monitoring, new ApprovalOptions(), new VerificationOptions());
        Given(new Fingerprint("shop-api", "slo_burn:availability", "availability"));
    }

    void Given(Fingerprint fingerprint)
    {
        _w.Incident = Incident.Open(Guid.NewGuid(), new Condition(fingerprint, Severity.Critical, "burning", []), Start.AddMinutes(-10));
        _w.Execution = new Execution(Guid.NewGuid(), _w.Incident.Id, new string('a', 64), ActionCatalog.RaiseMaxReplicas, "shop/api", Override,
            ExecutionStatus.Applied, "raised", Start.AddHours(2), Start, Start);
    }

    async Task<VerificationRunResult> Run(double minutes)
    {
        _w.UtcNow = Start.AddMinutes(minutes);
        return await _verify.RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_recovered_slo_is_verified_while_its_alert_is_still_open()
    {
        _w.Ratio = 0.001;
        await Run(0);
        await Run(14);
        Assert.Equal([VerificationStatus.Verifying], _w.Saves);
        await Run(15.2);
        await Run(16);
        Assert.Equal([VerificationStatus.Verifying, VerificationStatus.Verified], _w.Saves);
        Assert.Equal(("errors[5m]", (DateTime?)Start.AddMinutes(15)), Assert.Single(_w.Queries));
        Assert.Empty(_w.Sent);
        Assert.Empty(_w.Proposals);
    }

    [Fact]
    public async Task A_raise_that_did_not_help_proposes_ending_it_and_emails_once()
    {
        _w.Ratio = 0.2;
        await Run(0);
        await Run(15);
        await Run(16);
        Assert.Equal(VerificationStatus.NotImproved, _w.Execution.Verification!.Status);
        var p = Assert.Single(_w.Proposals);
        Assert.Equal((ActionCatalog.EndCapacityOverride, Override, Proposal.Verifier, ProposalStatus.Pending), (p.ActionId, p.Parameters["override"], p.CreatedBy, p.Status));
        Assert.Equal(p.Id, _w.Execution.Verification.FollowUpProposalId);
        Assert.Contains("until someone approves it", Assert.Single(_w.Sent).Body);
    }

    [Fact]
    public async Task A_retry_after_a_crash_reuses_the_pending_proposal()
    {
        _w.Ratio = 0.2;
        await Run(0);
        var before = _w.Execution;
        await Run(15);
        _w.Execution = before;
        await Run(15.5);
        Assert.Equal(Assert.Single(_w.Proposals).Id, _w.Execution.Verification!.FollowUpProposalId);
    }

    [Fact]
    public async Task Unreadable_metrics_postpone_the_decision()
    {
        await Run(0);
        _w.MetricsDown = true;
        Assert.Single((await Run(15)).Errors);
        Assert.False(_w.Execution.Verification!.IsDecided);
    }

    [Fact]
    public async Task A_change_that_ended_early_is_inconclusive_and_proposes_nothing()
    {
        await Run(0);
        _w.Execution = _w.Execution with { Status = ExecutionStatus.Expired, Message = "deleted", UpdatedAt = Start.AddMinutes(4) };
        await Run(5);
        Assert.Equal(VerificationStatus.Inconclusive, _w.Execution.Verification!.Status);
        Assert.Empty(_w.Proposals);
        Assert.Empty(_w.Sent);
    }

    [Fact]
    public async Task Nothing_is_proposed_for_a_resolved_incident()
    {
        _w.Ratio = 0.2;
        await Run(0);
        _w.Incident.Resolve("Ayse", Start.AddMinutes(2));
        await Run(15);
        Assert.Equal(VerificationStatus.NotImproved, _w.Execution.Verification!.Status);
        Assert.Empty(_w.Proposals);
        Assert.Single(_w.Sent);
    }

    [Fact]
    public async Task Ending_an_override_is_not_verified()
    {
        _w.Execution = _w.Execution with { Kind = ActionCatalog.EndCapacityOverride, OverrideRef = null, ExpiresAt = null };
        await Run(0);
        Assert.Empty(_w.Saves);
    }
}

public class VerifierBoundaryTests
{
    static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    static Proposal End(string by) => Proposal.Create(Guid.NewGuid(), Guid.NewGuid(), null, ActionCatalog.EndCapacityOverride,
        new Dictionary<string, string> { ["override"] = "shop/p-0123456789ab" }, by, ApprovalPolicy.Default, Now);

    [Fact]
    public void The_verifier_can_only_propose_an_end_and_can_never_decide()
    {
        var p = End(Proposal.Verifier);
        Assert.Throws<DomainException>(() => p.Approve(" ReapOps-Verifier ", p.Hash, Now));
        Assert.Throws<DomainException>(() => p.Reject(Proposal.Verifier, p.Hash, "no", Now));
        Assert.Throws<DomainException>(() => End("reapops-executor"));
        Assert.Throws<DomainException>(() => Proposal.Create(Guid.NewGuid(), Guid.NewGuid(), null, ActionCatalog.RaiseMaxReplicas,
            new Dictionary<string, string> { ["workload"] = "api", ["max_replicas"] = "6", ["hours"] = "2" }, Proposal.Verifier, ApprovalPolicy.Default, Now));
    }

    [Fact]
    public void The_agent_never_sees_the_end_action()
    {
        Assert.DoesNotContain(ActionCatalog.ForAgent, a => a.Id == ActionCatalog.EndCapacityOverride);
        Assert.NotNull(ActionCatalog.Find(ActionCatalog.EndCapacityOverride));
        Assert.Null(ActionCatalog.FindForAgent(ActionCatalog.EndCapacityOverride));
    }

    [Fact]
    public void The_verifier_cannot_reach_the_cluster_or_approvals() =>
        Assert.True(Types.InAssembly(typeof(VerifyExecutions).Assembly).That().HaveName(nameof(VerifyExecutions)).ShouldNot().HaveDependencyOnAny(
            "ReapOps.Application.Capacity.ICapacityOverrideCreator", "ReapOps.Application.Capacity.ICapacityWriter",
            "ReapOps.Application.Approvals.ApproveProposal", "ReapOps.Application.Approvals.IExecutionGateStore").GetResult().IsSuccessful);
}
