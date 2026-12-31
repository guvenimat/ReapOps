using NetArchTest.Rules;
using ReapOps.Application.Approvals;
using ReapOps.Application.Detection;
using ReapOps.Application.Capacity;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Infrastructure.Capacity;

namespace ReapOps.UnitTests;

public class CapacityRuleTests
{
    static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    static readonly CapacityLimits Limits = new(new Dictionary<string, int> { ["shop/api"] = 5 }, TimeSpan.FromHours(24));
    static readonly HpaState Hpa = new("shop", "api", 2, null, null);

    static CapacityOverride Override(int max = 4, DateTime? expires = null, string name = "raise", string target = "api") =>
        new("shop", name, new OverrideSpec(target, max, expires ?? Now.AddMinutes(30), "p1", "hash", ["Ayse"], "campaign"), null, false, []);

    [Fact]
    public void A_valid_override_passes() => Assert.Null(Limits.Rejection(Override(), Hpa, false, Now));

    [Theory]
    [InlineData(6, 30, "above the hard cap 5")]
    [InlineData(2, 30, "does not raise the current ceiling 2")]
    [InlineData(1, 30, "does not raise the current ceiling 2")]
    [InlineData(4, -1, "in the past")]
    [InlineData(4, 25 * 60, "more than 24 h away")]
    public void Caps_ttl_and_never_lowering_are_enforced(int max, int minutes, string reason) =>
        Assert.Contains(reason, Limits.Rejection(Override(max, Now.AddMinutes(minutes)), Hpa, false, Now));

    [Fact]
    public void Overrides_are_denied_without_a_configured_cap_and_one_per_autoscaler()
    {
        Assert.Contains("no hard cap is configured for shop/worker", Limits.Rejection(Override(target: "worker"), Hpa with { Name = "worker" }, false, Now));
        Assert.Contains("another override is already active", Limits.Rejection(Override(), Hpa, true, Now));
        Assert.Contains("another override is already active", Limits.Rejection(Override(), Hpa with { OverrideAnnotation = "shop/other" }, false, Now));
        Assert.Contains("does not exist", Limits.Rejection(Override(), null, false, Now));
        Assert.Contains("expiresAt is required", Limits.Rejection(Override() with { Spec = Override().Spec with { ExpiresAt = null } }, Hpa, false, Now));
    }

    [Fact]
    public void Restore_happens_only_when_the_autoscaler_still_carries_the_override()
    {
        var o = Override();
        Assert.Equal(RestoreOutcome.Restore, CapacityRules.Restore(o, Hpa with { MaxReplicas = 4, OverrideAnnotation = "shop/raise" }));
        Assert.Equal(RestoreOutcome.ChangedByOthers, CapacityRules.Restore(o, Hpa with { MaxReplicas = 7, OverrideAnnotation = "shop/raise" }));
        Assert.Equal(RestoreOutcome.AlreadyRestored, CapacityRules.Restore(o, Hpa));
        Assert.Equal(RestoreOutcome.AlreadyRestored, CapacityRules.Restore(o, null));
    }
}

public class ReconcileOverridesTests
{
    static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    sealed class Clock : IClock
    {
        public DateTime UtcNow { get; set; } = Start;
    }

    sealed class Cluster : ICapacityReader, ICapacityWriter
    {
        public readonly Dictionary<string, CapacityOverride> Overrides = [];
        public readonly Dictionary<string, HpaState> Hpas = [];
        public readonly List<string> Calls = [];

        public Task<IReadOnlyList<CapacityOverride>> OverridesAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CapacityOverride>>(Overrides.Values.Where(o => o.Namespace == @namespace).OrderBy(o => o.Name).ToList());

        public Task<HpaState?> HpaAsync(string @namespace, string name, CancellationToken ct) => Task.FromResult(Hpas.GetValueOrDefault($"{@namespace}/{name}"));

        public Task<CapacityOverride?> OverrideAsync(string @namespace, string name, CancellationToken ct) => Task.FromResult(Overrides.GetValueOrDefault(name));

        public Task ApplyAsync(HpaState hpa, int maxReplicas, string overrideRef, CancellationToken ct)
        {
            Calls.Add($"apply {hpa.Name} {maxReplicas}");
            Hpas[$"{hpa.Namespace}/{hpa.Name}"] = hpa with { MaxReplicas = maxReplicas, OriginalMaxAnnotation = hpa.MaxReplicas, OverrideAnnotation = overrideRef };
            return Task.CompletedTask;
        }

        public Task RestoreAsync(HpaState hpa, int originalMaxReplicas, CancellationToken ct)
        {
            Calls.Add($"restore {hpa.Name} {originalMaxReplicas}");
            Hpas[$"{hpa.Namespace}/{hpa.Name}"] = hpa with { MaxReplicas = originalMaxReplicas, OriginalMaxAnnotation = null, OverrideAnnotation = null };
            return Task.CompletedTask;
        }

        public Task ClearAnnotationsAsync(HpaState hpa, CancellationToken ct)
        {
            Calls.Add($"clear {hpa.Name}");
            Hpas[$"{hpa.Namespace}/{hpa.Name}"] = hpa with { OriginalMaxAnnotation = null, OverrideAnnotation = null };
            return Task.CompletedTask;
        }

        public Task SetStatusAsync(CapacityOverride o, OverrideStatus status, CancellationToken ct)
        {
            if (Overrides.ContainsKey(o.Name)) Overrides[o.Name] = Overrides[o.Name] with { Status = status };
            return Task.CompletedTask;
        }

        public Task SetFinalizerAsync(CapacityOverride o, bool present, CancellationToken ct)
        {
            Calls.Add($"finalizer {o.Name} {present}");
            if (!Overrides.TryGetValue(o.Name, out var current)) return Task.CompletedTask;
            if (!present && current.Deleting) Overrides.Remove(o.Name);
            else Overrides[o.Name] = current with { Finalizers = present ? [CapacityOverride.Finalizer] : [] };
            return Task.CompletedTask;
        }
    }

    sealed class Gate : IExecutionGate
    {
        public bool Enabled = true;
        public Task<bool> IsExecutionEnabledAsync(CancellationToken ct) => Task.FromResult(Enabled);
        public Task<KillSwitchState> KillSwitchAsync(CancellationToken ct) => Task.FromResult(new KillSwitchState(Enabled, null, null, null));
    }

    sealed class Audit : IAuditWriter
    {
        public readonly List<(string Action, string Target, string? Hash, string? Reason)> Rows = [];

        public Task AppendAsync(string actor, string action, string targetType, string targetId, string? proposalHash, string? reason,
            IReadOnlyDictionary<string, string> details, DateTime at, CancellationToken ct)
        {
            Assert.Equal(ReconcileOverrides.Actor, actor);
            Rows.Add((action, targetId, proposalHash, reason));
            return Task.CompletedTask;
        }
    }

    readonly Cluster _cluster = new();
    readonly Gate _gate = new();
    readonly Audit _audit = new();
    readonly Clock _clock = new();
    readonly ReconcileOverrides _reconcile;

    public ReconcileOverridesTests()
    {
        _cluster.Hpas["shop/api"] = new HpaState("shop", "api", 2, null, null);
        _reconcile = new ReconcileOverrides(_cluster, _cluster, _gate, _audit, _clock,
            new CapacityOptions { Namespaces = ["shop"], HardCaps = new() { ["shop/api"] = 5 } });
    }

    void Add(string name, int max = 4, int minutes = 30) =>
        _cluster.Overrides[name] = new CapacityOverride("shop", name, new OverrideSpec("api", max, Start.AddMinutes(minutes), "p1", $"hash-{name}", ["Ayse"], "campaign"),
            null, false, []);

    OverridePhase Phase(string name) => _cluster.Overrides[name].Phase;
    HpaState Api => _cluster.Hpas["shop/api"];

    [Fact]
    public async Task A_valid_override_is_applied_once_and_audited_with_the_proposal_hash()
    {
        Add("raise");
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Applied, 4, 2, "shop/raise"), (Phase("raise"), Api.MaxReplicas, Api.OriginalMaxAnnotation, Api.OverrideAnnotation));
        Assert.Equal(2, _cluster.Overrides["raise"].Status!.OriginalMaxReplicas);
        Assert.True(_cluster.Overrides["raise"].HasFinalizer);
        await _reconcile.RunAsync(CancellationToken.None);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Single(_cluster.Calls, c => c.StartsWith("apply", StringComparison.Ordinal));
        Assert.Equal([("capacity.applied", "shop/raise", "hash-raise", "campaign")], _audit.Rows);
    }

    [Fact]
    public async Task At_expiry_the_original_ceiling_is_restored()
    {
        Add("raise", minutes: 2);
        await _reconcile.RunAsync(CancellationToken.None);
        _clock.UtcNow = Start.AddMinutes(3);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Expired, 2, (string?)null), (Phase("raise"), Api.MaxReplicas, Api.OverrideAnnotation));
        Assert.False(_cluster.Overrides["raise"].HasFinalizer);
        Assert.Equal(["capacity.applied", "capacity.restored"], _audit.Rows.Select(r => r.Action));
    }

    [Fact]
    public async Task Deleting_an_applied_override_restores_and_releases_the_finalizer()
    {
        Add("raise");
        await _reconcile.RunAsync(CancellationToken.None);
        _cluster.Overrides["raise"] = _cluster.Overrides["raise"] with { Deleting = true };
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal(2, Api.MaxReplicas);
        Assert.Empty(_cluster.Overrides);
    }

    [Fact]
    public async Task A_second_override_on_the_same_autoscaler_is_rejected()
    {
        Add("first");
        await _reconcile.RunAsync(CancellationToken.None);
        Add("second", max: 5);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Applied, OverridePhase.Rejected, 4), (Phase("first"), Phase("second"), Api.MaxReplicas));
        Assert.Contains("another override", _cluster.Overrides["second"].Status!.Message);
    }

    [Fact]
    public async Task A_cap_violation_is_rejected_without_touching_the_autoscaler()
    {
        Add("huge", max: 9);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Rejected, 2), (Phase("huge"), Api.MaxReplicas));
        Assert.DoesNotContain(_cluster.Calls, c => c.StartsWith("apply", StringComparison.Ordinal));
        Assert.Equal("capacity.rejected", Assert.Single(_audit.Rows).Action);
    }

    [Fact]
    public async Task The_kill_switch_holds_new_overrides_but_never_blocks_a_restore()
    {
        _gate.Enabled = false;
        Add("raise", minutes: 10);
        await _reconcile.RunAsync(CancellationToken.None);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Held, 2), (Phase("raise"), Api.MaxReplicas));
        Assert.Single(_audit.Rows, r => r.Action == "capacity.held");
        _gate.Enabled = true;
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Applied, 4), (Phase("raise"), Api.MaxReplicas));
        _gate.Enabled = false;
        _clock.UtcNow = Start.AddMinutes(11);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Expired, 2), (Phase("raise"), Api.MaxReplicas));
    }

    [Fact]
    public async Task A_ceiling_changed_by_someone_else_fails_without_a_fight()
    {
        Add("raise", minutes: 5);
        await _reconcile.RunAsync(CancellationToken.None);
        _cluster.Hpas["shop/api"] = Api with { MaxReplicas = 7 };
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal(OverridePhase.Failed, Phase("raise"));
        _clock.UtcNow = Start.AddMinutes(6);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((7, "shop/raise"), (Api.MaxReplicas, Api.OverrideAnnotation));
        Assert.DoesNotContain(_cluster.Calls, c => c.StartsWith("restore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_sweeper_restores_expired_overrides_and_tolerates_the_controller()
    {
        Add("raise", minutes: 2);
        await _reconcile.RunAsync(CancellationToken.None);
        _clock.UtcNow = Start.AddMinutes(3);
        var swept = await _reconcile.SweepAsync(CancellationToken.None);
        Assert.Equal((1, 0), (swept.Restored, swept.Errors.Count));
        Assert.Equal((OverridePhase.Expired, 2), (Phase("raise"), Api.MaxReplicas));

        _cluster.Overrides["raise"] = _cluster.Overrides["raise"] with { Status = _cluster.Overrides["raise"].Status! with { Phase = OverridePhase.Applied } };
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Expired, "already restored"), (Phase("raise"), _cluster.Overrides["raise"].Status!.Message));
        Assert.Single(_cluster.Calls, c => c.StartsWith("restore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deleting_a_failed_override_clears_its_stale_annotations_without_touching_the_ceiling()
    {
        Add("raise", minutes: 5);
        await _reconcile.RunAsync(CancellationToken.None);
        _cluster.Hpas["shop/api"] = Api with { MaxReplicas = 2 };
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal(OverridePhase.Failed, Phase("raise"));
        Assert.Equal("shop/raise", Api.OverrideAnnotation);

        _cluster.Overrides["raise"] = _cluster.Overrides["raise"] with { Deleting = true };
        var result = await _reconcile.RunAsync(CancellationToken.None);
        Assert.Empty(_cluster.Overrides);
        Assert.Equal((1, 2, (string?)null, (int?)null), (result.Cleared, Api.MaxReplicas, Api.OverrideAnnotation, Api.OriginalMaxAnnotation));
        var row = Assert.Single(_audit.Rows, r => r.Action == "capacity.annotations_cleared");
        Assert.Equal(("shop/api", "shop/raise no longer exists"), (row.Target, row.Reason));
        Assert.DoesNotContain(_cluster.Calls, c => c.StartsWith("restore", StringComparison.Ordinal));

        Add("again", max: 3);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Applied, 3), (Phase("again"), Api.MaxReplicas));
    }

    [Fact]
    public async Task The_sweeper_clears_annotations_of_a_missing_override_but_keeps_live_ones()
    {
        _cluster.Hpas["shop/api"] = Api with { MaxReplicas = 4, OriginalMaxAnnotation = 2, OverrideAnnotation = "shop/gone" };
        var swept = await _reconcile.SweepAsync(CancellationToken.None);
        Assert.Equal((1, 4, (string?)null), (swept.Cleared, Api.MaxReplicas, Api.OverrideAnnotation));

        _cluster.Hpas["shop/api"] = Api with { MaxReplicas = 2 };
        Add("live");
        await _reconcile.RunAsync(CancellationToken.None);
        _cluster.Overrides["live"] = _cluster.Overrides["live"] with { Status = _cluster.Overrides["live"].Status! with { Phase = OverridePhase.Failed } };
        swept = await _reconcile.SweepAsync(CancellationToken.None);
        Assert.Equal((0, "shop/live"), (swept.Cleared, Api.OverrideAnnotation));
    }

    [Fact]
    public async Task A_crash_between_patch_and_status_is_recovered_without_a_second_patch()
    {
        Add("raise");
        _cluster.Hpas["shop/api"] = Api with { MaxReplicas = 4, OriginalMaxAnnotation = 2, OverrideAnnotation = "shop/raise" };
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Applied, 2), (Phase("raise"), _cluster.Overrides["raise"].Status!.OriginalMaxReplicas));
        Assert.DoesNotContain(_cluster.Calls, c => c.StartsWith("apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_override_that_expires_before_it_is_applied_is_closed()
    {
        _gate.Enabled = false;
        Add("raise", minutes: 1);
        await _reconcile.RunAsync(CancellationToken.None);
        _clock.UtcNow = Start.AddMinutes(2);
        await _reconcile.RunAsync(CancellationToken.None);
        Assert.Equal((OverridePhase.Expired, 2), (Phase("raise"), Api.MaxReplicas));
    }
}

public class CapacityAdapterTests
{
    [Fact]
    public void Overrides_and_autoscalers_are_parsed_and_patches_are_merge_patches()
    {
        var list = KubernetesCapacityClient.ParseOverrides("""
            {"items":[{"metadata":{"name":"raise","namespace":"shop","finalizers":["ops.reapops.dev/restore"],"deletionTimestamp":"2026-12-07T12:00:00Z"},
              "spec":{"target":"api","maxReplicas":4,"expiresAt":"2026-12-07T12:30:00Z","proposalHash":"abc","approvedBy":["Ayse","Bora"]},
              "status":{"phase":"Applied","originalMaxReplicas":2,"appliedAt":"2026-12-07T12:01:00Z"}},
             {"metadata":{"name":"new","namespace":"shop"},"spec":{"target":"api","maxReplicas":3}}]}
            """);
        var o = list[0];
        Assert.Equal(("shop/raise", 4, OverridePhase.Applied, 2, true, true), (o.Ref, o.Spec.MaxReplicas, o.Phase, o.Status!.OriginalMaxReplicas, o.Deleting, o.HasFinalizer));
        Assert.Equal(new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc), o.Spec.ExpiresAt);
        Assert.Equal(["Ayse", "Bora"], o.Spec.ApprovedBy);
        Assert.Equal((OverridePhase.Pending, (DateTime?)null), (list[1].Phase, list[1].Spec.ExpiresAt));

        var hpa = KubernetesCapacityClient.ParseHpa("""
            {"metadata":{"name":"api","namespace":"shop","annotations":{"ops.reapops.dev/original-max-replicas":"2","ops.reapops.dev/override":"shop/raise"}},"spec":{"maxReplicas":4}}
            """);
        Assert.Equal(new HpaState("shop", "api", 4, 2, "shop/raise"), hpa);

        Assert.Equal("""{"metadata":{"annotations":{"ops.reapops.dev/original-max-replicas":"2","ops.reapops.dev/override":"shop/raise"}},"spec":{"maxReplicas":4}}""",
            KubernetesCapacityClient.HpaPatch(4, 2, "shop/raise"));
        Assert.Equal("""{"metadata":{"annotations":{"ops.reapops.dev/original-max-replicas":null,"ops.reapops.dev/override":null}},"spec":{"maxReplicas":2}}""",
            KubernetesCapacityClient.HpaPatch(2, null, null));
        Assert.Contains("\"phase\":\"Held\"", KubernetesCapacityClient.StatusPatch(new OverrideStatus(OverridePhase.Held, Message: "kill switch")));
        Assert.Equal("""{"apiVersion":"ops.reapops.dev/v1alpha1","kind":"CapacityOverride","metadata":{"name":"p-abc","namespace":"shop","labels":{"app.kubernetes.io/managed-by":"reapops-executor"}},"spec":{"target":"api","maxReplicas":6,"expiresAt":"2026-12-07T14:00:00Z","proposalId":"p1","proposalHash":"abc","approvedBy":["Bora"],"reason":"r"}}""",
            KubernetesCapacityClient.CreateBody(new CapacityOverride("shop", "p-abc", new OverrideSpec("api", 6, new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc), "p1", "abc", ["Bora"], "r"), null, false, [])));
    }
}

public class CapacityArchitectureTests
{
    [Fact]
    public void The_diagnosis_path_cannot_reach_capacity_writes() =>
        Assert.True(Types.InAssembly(typeof(Application.Diagnosis.DiagnoseIncident).Assembly).That().ResideInNamespace("ReapOps.Application.Diagnosis")
            .ShouldNot().HaveDependencyOnAny("ReapOps.Application.Capacity", "ReapOps.Domain.Capacity").GetResult().IsSuccessful);

    [Fact]
    public void Only_the_executor_can_create_capacity_overrides()
    {
        var types = Types.InAssembly(typeof(ExecuteApprovedProposals).Assembly);
        Assert.True(types.That().HaveDependencyOn("ReapOps.Application.Capacity.ICapacityOverrideCreator").And().DoNotHaveName(nameof(ICapacityOverrideCreator))
            .Should().HaveName(nameof(ExecuteApprovedProposals)).GetResult().IsSuccessful);
        Assert.True(types.That().ResideInNamespace("ReapOps.Application.Approvals").Or().ResideInNamespace("ReapOps.Application.Diagnosis")
            .ShouldNot().HaveDependencyOnAny("ReapOps.Application.Capacity.ICapacityOverrideCreator", "ReapOps.Application.Capacity.ICapacityWriter",
                "ReapOps.Application.Capacity.ExecuteApprovedProposals").GetResult().IsSuccessful);
    }

    [Fact]
    public void Only_the_reconcile_use_case_depends_on_the_capacity_writer() =>
        Assert.True(Types.InAssembly(typeof(ReconcileOverrides).Assembly).That().HaveDependencyOn("ReapOps.Application.Capacity.ICapacityWriter")
            .And().DoNotHaveName(nameof(ICapacityWriter)).Should().HaveName(nameof(ReconcileOverrides)).GetResult().IsSuccessful);
}

public class ExecuteApprovedProposalsTests
{
    static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    static readonly Guid IncidentId = Guid.Parse("0193a000-0000-7000-8000-000000000002");

    sealed class Clock : IClock
    {
        public DateTime UtcNow { get; set; } = Start;
    }

    sealed class Gate : IExecutionGate
    {
        public bool Enabled = true;
        public Task<bool> IsExecutionEnabledAsync(CancellationToken ct) => Task.FromResult(Enabled);
        public Task<KillSwitchState> KillSwitchAsync(CancellationToken ct) => Task.FromResult(new KillSwitchState(Enabled, null, null, null));
    }

    sealed class Store : IExecutionReader, IExecutionStore, IProposalReader
    {
        public readonly Dictionary<Guid, Proposal> Proposals = [];
        public readonly Dictionary<Guid, Execution> Executions = [];
        public readonly List<(string Actor, ExecutionStatus Status)> Saves = [];

        public Task<IReadOnlyList<Guid>> CandidatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>(Proposals.Values
            .Where(p => p.Status == ProposalStatus.Approved && (!Executions.TryGetValue(p.Id, out var e) || e.Status == ExecutionStatus.Held))
            .Select(p => p.Id).ToList());
        public Task<Execution?> GetAsync(Guid proposalId, CancellationToken ct) => Task.FromResult(Executions.GetValueOrDefault(proposalId));
        public Task<IReadOnlyList<Execution>> OpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>(Executions.Values
            .Where(e => e.Status is ExecutionStatus.Created or ExecutionStatus.Applied).ToList());
        public Task<IReadOnlyList<Execution>> ForIncidentAsync(Guid incidentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Execution>>(Executions.Values.Where(e => e.IncidentId == incidentId).ToList());

        public Task SaveAsync(Execution execution, string actor, CancellationToken ct)
        {
            Executions[execution.ProposalId] = execution;
            Saves.Add((actor, execution.Status));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Execution>> ToVerifyAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Execution>>([]);
        public Task<bool> SaveVerificationAsync(Execution execution, DateTime at, string actor, CancellationToken ct) => Task.FromResult(false);

        Task<Proposal?> IProposalReader.GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Proposals.GetValueOrDefault(id));
        Task<IReadOnlyList<Proposal>> IProposalReader.ForIncidentAsync(Guid incidentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Proposal>>(Proposals.Values.ToList());
        public Task<IReadOnlyList<Proposal>> PendingAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Proposal>>([]);
    }

    sealed class Cluster : ICapacityOverrideCreator, ICapacityReader
    {
        public readonly Dictionary<string, CapacityOverride> Overrides = [];
        public int Posts;

        public Task<bool> CreateAsync(CapacityOverride o, CancellationToken ct)
        {
            Posts++;
            return Task.FromResult(Overrides.TryAdd(o.Ref, o));
        }

        public Task<bool> DeleteAsync(string @namespace, string name, CancellationToken ct) => Task.FromResult(Overrides.Remove($"{@namespace}/{name}"));

        public Task<CapacityOverride?> OverrideAsync(string @namespace, string name, CancellationToken ct) =>
            Task.FromResult(Overrides.GetValueOrDefault($"{@namespace}/{name}"));
        public Task<IReadOnlyList<CapacityOverride>> OverridesAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CapacityOverride>>(Overrides.Values.ToList());
        public HpaState? Hpa { get; set; }
        public Task<HpaState?> HpaAsync(string @namespace, string name, CancellationToken ct) => Task.FromResult(Hpa);
    }

    sealed class NoMetrics : IMetricsReader
    {
        public Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct) => Task.FromResult<double?>(null);
        public Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<ReapOps.Domain.Incidents.Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Incidents.Sample>>([]);
        public Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MetricSeries>>([]);
    }

    sealed class OneNode(long freeMemoryMi) : ReapOps.Application.Nodes.INodeReader
    {
        public Task<IReadOnlyList<ReapOps.Domain.Nodes.NodeState>> NodesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ReapOps.Domain.Nodes.NodeState>>(
        [
            new("n1", new Dictionary<string, string> { ["Ready"] = "True" }, new(8000, (2048 + freeMemoryMi) << 20), new(8000, (2048 + freeMemoryMi) << 20), "v1", "os", "k", [], false),
        ]);
        public Task<IReadOnlyList<ReapOps.Domain.Nodes.PodPlacement>> PlacementsAsync(string @namespace, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Nodes.PodPlacement>>(
                [new(@namespace, "api-1", "api", "n1", "Running", new(100, 2048L << 20), null)]);
    }

    ExecuteApprovedProposals WithRoom(long freeMemoryMi) => new(_store, _store, _store, _gate, _cluster, _cluster, _clock,
        new CapacityOptions { Namespaces = ["shop"], HardCaps = new() { ["shop/api"] = 8 } }, new ExecutionOptions(), _incidents, _notifier,
        new NodeRoomCheck(new ReapOps.Application.Nodes.NodeQueries(new OneNode(freeMemoryMi), new NoMetrics(),
            new MonitoringOptions { Services = [new MonitoredService { Name = "shop-api", Namespace = "shop" }] })));

    [Fact]
    public async Task The_executor_refuses_a_raise_without_room_on_the_nodes()
    {
        _cluster.Hpa = new HpaState("shop", "api", 2, null, null, "api");
        var p = Approved(parameters: new() { ["workload"] = "api", ["max_replicas"] = "6", ["hours"] = "1" });
        await WithRoom(4096).RunAsync(CancellationToken.None);
        Assert.Equal((ExecutionStatus.Failed, 0), (Of(p).Status, _cluster.Posts));
        Assert.Contains("not enough room on the nodes: 4 extra replicas x (cpu 100m, memory 2Gi) need room for 4 pods; the nodes fit 2", Of(p).Message);

        var q = Approved(parameters: new() { ["workload"] = "api", ["max_replicas"] = "4", ["hours"] = "1" });
        await WithRoom(4096).RunAsync(CancellationToken.None);
        Assert.Equal((ExecutionStatus.Created, 1), (Of(q).Status, _cluster.Posts));
    }

    readonly Store _store = new();
    readonly Cluster _cluster = new();
    readonly Gate _gate = new();
    readonly Clock _clock = new();
    readonly ExecuteApprovedProposals _execute;

    public ExecuteApprovedProposalsTests() => _execute = new ExecuteApprovedProposals(_store, _store, _store, _gate, _cluster, _cluster, _clock,
        new CapacityOptions { Namespaces = ["shop"], HardCaps = new() { ["shop/api"] = 8, ["other/api"] = 8 } }, new ExecutionOptions(), _incidents, _notifier);

    sealed class Incidents : IIncidentReader
    {
        public readonly Dictionary<Guid, ReapOps.Domain.Incidents.Incident> All = [];
        public Task<IReadOnlyList<ReapOps.Domain.Incidents.Incident>> ActiveAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Incidents.Incident>>(All.Values.ToList());
        public Task<ReapOps.Domain.Incidents.Incident?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(All.GetValueOrDefault(id));
        public Task<IReadOnlyList<IncidentSummary>> ListAsync(ReapOps.Domain.Incidents.IncidentStatus? status, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IncidentSummary>>([]);
        public Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct) => Task.FromResult<IReadOnlyList<TimelineEntry>>([]);
        public Task<IReadOnlyList<ReapOps.Domain.Incidents.MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReapOps.Domain.Incidents.MaintenanceWindow>>([]);
        public Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct) => Task.FromResult(0);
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

    readonly Incidents _incidents = new();
    readonly Notifier _notifier = new();

    Proposal Approved(string action = "raise_max_replicas", Dictionary<string, string>? parameters = null)
    {
        var p = Proposal.Create(Guid.NewGuid(), IncidentId, null, action,
            parameters ?? new Dictionary<string, string> { ["workload"] = "api", ["max_replicas"] = "6", ["hours"] = "2" }, "Ayse", ApprovalPolicy.Default, _clock.UtcNow);
        p.Approve("Bora", p.Hash, _clock.UtcNow);
        _store.Proposals[p.Id] = p;
        return p;
    }

    Execution Of(Proposal p) => _store.Executions[p.Id];

    Task Run() => _execute.RunAsync(CancellationToken.None);

    [Fact]
    public async Task An_approved_raise_creates_one_deterministic_override_and_retries_count_as_success()
    {
        var p = Approved();
        await Run();
        var o = Assert.Single(_cluster.Overrides.Values);
        Assert.Equal(($"p-{p.Hash[..12]}", "shop", "api", 6, Start.AddHours(2), p.Hash, p.Id.ToString()),
            (o.Name, o.Namespace, o.Spec.Target, o.Spec.MaxReplicas, o.Spec.ExpiresAt, o.Spec.ProposalHash, o.Spec.ProposalId));
        Assert.Equal(["Bora"], o.Spec.ApprovedBy);
        Assert.Equal((ExecutionStatus.Created, "shop/api", $"shop/p-{p.Hash[..12]}"), (Of(p).Status, Of(p).Target, Of(p).OverrideRef));
        Assert.All(_store.Saves, s => Assert.Equal(ExecuteApprovedProposals.Actor, s.Actor));

        _store.Executions.Remove(p.Id);
        await Run();
        Assert.Equal((2, 1, ExecutionStatus.Created), (_cluster.Posts, _cluster.Overrides.Count, Of(p).Status));
        Assert.Contains("already existed", Of(p).Message);
        await Run();
        Assert.Equal(2, _cluster.Posts);
    }

    [Fact]
    public async Task The_override_status_is_mirrored_once_per_change()
    {
        var p = Approved();
        await Run();
        var o = Assert.Single(_cluster.Overrides.Values);
        _cluster.Overrides[o.Ref] = o with { Status = new OverrideStatus(OverridePhase.Applied, 2, Start, null, "maxReplicas raised from 2 to 6") };
        await Run();
        await Run();
        Assert.Equal((ExecutionStatus.Applied, "maxReplicas raised from 2 to 6"), (Of(p).Status, Of(p).Message));
        _cluster.Overrides[o.Ref] = o with { Status = new OverrideStatus(OverridePhase.Expired, 2, Start, Start.AddHours(2), "maxReplicas restored to 2 (expired)") };
        await Run();
        await Run();
        Assert.Equal(ExecutionStatus.Expired, Of(p).Status);
        Assert.Equal([ExecutionStatus.Created, ExecutionStatus.Applied, ExecutionStatus.Expired], _store.Saves.Select(s => s.Status));
    }

    [Fact]
    public async Task An_applied_override_reverted_by_someone_else_is_recorded_and_emailed_once()
    {
        var p = Approved();
        await Run();
        var o = Assert.Single(_cluster.Overrides.Values);
        _cluster.Overrides[o.Ref] = o with { Status = new OverrideStatus(OverridePhase.Applied, 2, Start, null, "maxReplicas raised from 2 to 6") };
        await Run();
        _cluster.Overrides[o.Ref] = o with { Status = new OverrideStatus(OverridePhase.Failed, 2, Start, null, "the autoscaler shop/api was changed by someone else") };
        await Run();
        await Run();
        Assert.Equal(ExecutionStatus.Failed, Of(p).Status);
        Assert.StartsWith(ExecuteApprovedProposals.Reverted, Of(p).Message);
        var mail = Assert.Single(_notifier.Sent);
        Assert.Equal((IncidentId, "capacity"), (mail.IncidentId, mail.Kind));
        Assert.Contains(ExecuteApprovedProposals.Reverted, mail.Subject);
        Assert.Contains("RespectIgnoreDifferences", mail.Body);
    }

    [Fact]
    public async Task A_rejected_or_deleted_override_closes_the_execution()
    {
        var p = Approved();
        await Run();
        var o = Assert.Single(_cluster.Overrides.Values);
        _cluster.Overrides[o.Ref] = o with { Status = new OverrideStatus(OverridePhase.Rejected, Message: "another override is already active") };
        await Run();
        Assert.Equal((ExecutionStatus.Rejected, "another override is already active"), (Of(p).Status, Of(p).Message));
        Assert.Empty(_notifier.Sent);

        var q = Approved(parameters: new() { ["workload"] = "api", ["max_replicas"] = "7", ["hours"] = "1" });
        await Run();
        _cluster.Overrides.Remove(Of(q).OverrideRef!);
        await Run();
        Assert.Equal(ExecutionStatus.Expired, Of(q).Status);
    }

    [Fact]
    public async Task The_kill_switch_holds_the_execution_until_it_is_enabled()
    {
        _gate.Enabled = false;
        var p = Approved();
        await Run();
        await Run();
        Assert.Equal((ExecutionStatus.Held, 0), (Of(p).Status, _cluster.Posts));
        Assert.Single(_store.Saves);
        _gate.Enabled = true;
        _clock.UtcNow = Start.AddMinutes(5);
        await Run();
        Assert.Equal((ExecutionStatus.Created, 1), (Of(p).Status, _cluster.Posts));
    }

    [Fact]
    public async Task A_stale_approval_expires_instead_of_executing()
    {
        var p = Approved();
        _clock.UtcNow = Start.AddMinutes(16);
        await Run();
        Assert.Equal((ExecutionStatus.Expired, 0), (Of(p).Status, _cluster.Posts));
        Assert.Contains("approve it again", Of(p).Message);
    }

    [Fact]
    public async Task A_tampered_proposal_fails_the_integrity_check()
    {
        var p = Approved();
        var tampered = Proposal.Restore(p.Id, p.IncidentId, null, p.ActionId,
            new Dictionary<string, string>(p.Parameters) { ["max_replicas"] = "8" }, p.Risk, p.Hash, p.RequiredApprovals, p.Status, p.CreatedBy,
            p.CreatedAt, p.ExpiresAt, p.ClosedBy, p.CloseReason, p.ClosedAt, p.Approvals, p.Version);
        _store.Proposals[p.Id] = tampered;
        await Run();
        Assert.Equal((ExecutionStatus.Failed, 0), (Of(p).Status, _cluster.Posts));
        Assert.StartsWith("integrity", Of(p).Message);
    }

    [Theory]
    [InlineData("checkout", "6", "2", "is not an autoscaler with a configured hard cap")]
    [InlineData("api", "9", "2", "above the hard cap 8")]
    [InlineData("api", "6", "30", "more than the maximum of 24")]
    public async Task Raises_outside_the_caps_fail_without_creating_anything(string workload, string max, string hours, string message)
    {
        var p = Proposal.Restore(Guid.NewGuid(), IncidentId, null, "raise_max_replicas",
            new Dictionary<string, string> { ["workload"] = workload, ["max_replicas"] = max, ["hours"] = hours }, Risk.Medium,
            Proposal.ComputeHash(IncidentId, "raise_max_replicas", new Dictionary<string, string> { ["workload"] = workload, ["max_replicas"] = max, ["hours"] = hours }),
            1, ProposalStatus.Approved, "Ayse", Start, Start.AddMinutes(30), "Bora", "approved", Start, [new Approval("Bora", "h", Start)], 1);
        _store.Proposals[p.Id] = p;
        await Run();
        Assert.Equal((ExecutionStatus.Failed, 0), (Of(p).Status, _cluster.Posts));
        Assert.Contains(message, Of(p).Message);
    }

    [Fact]
    public async Task An_approved_end_deletes_the_override_and_closes_the_raise()
    {
        var raise = Approved();
        await Run();
        var reference = Of(raise).OverrideRef!;
        _gate.Enabled = false;
        var end = Approved("end_capacity_override", new() { ["override"] = reference });
        await Run();
        Assert.Equal((ExecutionStatus.Held, 1), (Of(end).Status, _cluster.Overrides.Count));
        _gate.Enabled = true;
        await Run();
        Assert.Empty(_cluster.Overrides);
        Assert.Equal((ExecutionStatus.Applied, (string?)null, ExecutionStatus.Expired), (Of(end).Status, Of(end).OverrideRef, Of(raise).Status));

        var again = Approved("end_capacity_override", new() { ["override"] = reference });
        await Run();
        Assert.Contains("nothing to end", Of(again).Message);
    }

    [Theory]
    [InlineData("other/p-0123456789ab", "is not watched")]
    [InlineData("shop/api", "is not the name of an override created by ReapOps")]
    [InlineData("shop/p-0123456789ab", "was not created by ReapOps")]
    public async Task Only_overrides_created_by_reapops_in_watched_namespaces_can_be_ended(string reference, string message)
    {
        var foreign = new CapacityOverride("shop", "p-0123456789ab", new OverrideSpec("api", 6, Start.AddHours(1), null, null, [], null), null, false, []);
        _cluster.Overrides[foreign.Ref] = foreign;
        var end = Approved("end_capacity_override", new() { ["override"] = reference });
        await new ExecuteApprovedProposals(_store, _store, _store, _gate, _cluster, _cluster, _clock, new CapacityOptions { Namespaces = ["shop"] },
            new ExecutionOptions(), _incidents, _notifier).RunAsync(CancellationToken.None);
        Assert.Equal((ExecutionStatus.Failed, 1), (Of(end).Status, _cluster.Overrides.Count));
        Assert.Contains(message, Of(end).Message);
    }

    [Fact]
    public async Task Other_actions_are_marked_unsupported_once()
    {
        var p = Approved("code_fix", new() { ["summary"] = "fix the pool" });
        await Run();
        await Run();
        Assert.Equal((ExecutionStatus.Unsupported, ExecuteApprovedProposals.Unsupported), (Of(p).Status, Of(p).Message));
        Assert.Single(_store.Saves);
        Assert.Equal(0, _cluster.Posts);
    }
}
