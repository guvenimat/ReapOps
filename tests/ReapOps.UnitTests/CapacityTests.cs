using NetArchTest.Rules;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Ports;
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
    }
}

public class CapacityArchitectureTests
{
    [Fact]
    public void The_diagnosis_path_cannot_reach_capacity_writes() =>
        Assert.True(Types.InAssembly(typeof(Application.Diagnosis.DiagnoseIncident).Assembly).That().ResideInNamespace("ReapOps.Application.Diagnosis")
            .ShouldNot().HaveDependencyOnAny("ReapOps.Application.Capacity", "ReapOps.Domain.Capacity").GetResult().IsSuccessful);

    [Fact]
    public void Only_the_reconcile_use_case_depends_on_the_capacity_writer() =>
        Assert.True(Types.InAssembly(typeof(ReconcileOverrides).Assembly).That().HaveDependencyOn("ReapOps.Application.Capacity.ICapacityWriter")
            .And().DoNotHaveName(nameof(ICapacityWriter)).Should().HaveName(nameof(ReconcileOverrides)).GetResult().IsSuccessful);
}
