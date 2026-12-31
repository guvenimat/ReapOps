using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.GitOps;

namespace ReapOps.Application.GitOps;

public sealed class GitOpsWorkload
{
    public string ValuesPath { get; set; } = "";
    public string? MaxCpu { get; set; }
    public string? MaxMemory { get; set; }
}

public sealed class RateLimitRoute
{
    public string Middleware { get; set; } = "";
    public List<string> Paths { get; set; } = [];
    public int MinPerMinute { get; set; } = 1;
}

public sealed class RateLimitOptions
{
    public string ValuesPath { get; set; } = "";
    public Dictionary<string, RateLimitRoute> Routes { get; set; } = [];

    public bool IsEnabled => ValuesPath.Length > 0 && Routes.Count > 0;

    public IReadOnlyDictionary<string, RateLimitTarget> Targets() =>
        Routes.ToDictionary(r => r.Key, r => new RateLimitTarget(r.Value.Middleware, r.Value.Paths, r.Value.MinPerMinute), StringComparer.Ordinal);
}

public sealed class GitOpsOptions
{
    public string Repo { get; set; } = "";
    public string BaseBranch { get; set; } = "main";
    public string FilePath { get; set; } = "";
    public TimeSpan RolloutTimeout { get; set; } = TimeSpan.FromMinutes(30);
    public int PollSeconds { get; set; } = 60;
    public Dictionary<string, GitOpsWorkload> Workloads { get; set; } = [];

    public RateLimitOptions RateLimits { get; set; } = new();
    public CodeFixOptions CodeFix { get; set; } = new();

    public bool IsEnabled => Repo.Length > 0 && FilePath.Length > 0;

    public IReadOnlyDictionary<string, LimitTarget> Targets() => Workloads.Where(w => w.Value.ValuesPath.Length > 0)
        .ToDictionary(w => w.Key, w => new LimitTarget(w.Value.ValuesPath, w.Value.MaxCpu, w.Value.MaxMemory), StringComparer.Ordinal);
}

public enum PullRequestState { Open, Merged, Closed }

public sealed record PullRequest(int Number, string Url, PullRequestState State, DateTime? MergedAt);

public sealed record ValuesChange(string Branch, string ValuesPath, IReadOnlyList<KeyValuePair<string, string>> Values, string Title, string Body);

public sealed class GitOpsRefusedException(string message) : Exception(message);

public interface IGitOpsRepository
{
    bool IsConfigured { get; }
    Task<PullRequest?> FindAsync(string branch, CancellationToken ct);
    Task<PullRequest> OpenAsync(ValuesChange change, CancellationToken ct);
    Task<PullRequest> GetAsync(int number, CancellationToken ct);
}

public interface IWorkloadLimitsReader
{
    Task<WorkloadLimits?> LimitsAsync(string @namespace, string workload, CancellationToken ct);
}

public interface IRateLimitReader
{
    Task<int?> RequestsPerMinuteAsync(string @namespace, string middleware, CancellationToken ct);
}

public sealed record PullRequestStep(ExecutionStatus Status, string Message, string? Target = null, string? Url = null);

public sealed class PullRequestExecutor(IGitOpsRepository repository, IWorkloadLimitsReader workloads, IRateLimitReader rateLimits, GitOpsOptions options,
    CapacityOptions capacity, IProposalReader proposals, IClock clock)
{
    readonly Dictionary<Guid, DateTime> _polledAt = [];

    public bool IsConfigured => options.IsEnabled && repository.IsConfigured;

    public bool Supports(string actionId) => IsConfigured
        && (actionId == ActionCatalog.RaiseResources || (actionId == ActionCatalog.TightenRateLimit && options.RateLimits.IsEnabled));

    public static string Branch(string proposalHash) => $"reapops/p-{proposalHash[..12]}";

    public async Task<PullRequestStep> OpenAsync(Proposal p, CancellationToken ct)
    {
        string? target = null;
        try
        {
            var branch = Branch(p.Hash);
            var existing = await repository.FindAsync(branch, ct);
            var (plan, error) = await PlanAsync(p, existing is null, ct);
            if (plan is null) return new(ExecutionStatus.Failed, error!);
            target = plan.Target;
            if (existing is not null) return new(ExecutionStatus.Created, $"pull request #{existing.Number} already existed", target, existing.Url);
            if (plan.Refusal is { } reason) return new(ExecutionStatus.Failed, reason, target);
            var pr = await repository.OpenAsync(Compose(p, plan, branch), ct);
            return new(ExecutionStatus.Created, $"pull request #{pr.Number} opened: {plan.Description}; a person has to merge it", target, pr.Url);
        }
        catch (GitOpsRefusedException ex)
        {
            return new(ExecutionStatus.Failed, ex.Message, target);
        }
    }

    public async Task<PullRequestStep?> FollowAsync(Execution e, CancellationToken ct)
    {
        if (e.Status != ExecutionStatus.Created || e.PullRequestUrl is not { } url) return null;
        var now = clock.UtcNow;
        if (_polledAt.TryGetValue(e.ProposalId, out var last) && now - last < TimeSpan.FromSeconds(options.PollSeconds)) return null;
        _polledAt[e.ProposalId] = now;
        if (!int.TryParse(url[(url.LastIndexOf('/') + 1)..], out var number))
            return End(e, ExecutionStatus.Failed, $"'{url}' is not a pull request address");
        PullRequest pr;
        try
        {
            pr = await repository.GetAsync(number, ct);
        }
        catch (GitOpsRefusedException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        if (pr.State == PullRequestState.Open) return null;
        if (pr.State == PullRequestState.Closed) return End(e, ExecutionStatus.Rejected, $"pull request #{number} was closed without merging");

        if (await proposals.GetAsync(e.ProposalId, ct) is not { } p) return null;
        var (plan, error) = await PlanAsync(p, false, ct);
        if (plan is null) return End(e, ExecutionStatus.Failed, $"pull request #{number} was merged, but its target can no longer be checked: {error}");
        if (plan.IsLive) return End(e, ExecutionStatus.Applied, $"pull request #{number} merged and rolled out: {plan.Description}");
        if (now - (pr.MergedAt ?? e.UpdatedAt) > options.RolloutTimeout)
            return End(e, ExecutionStatus.Failed,
                $"pull request #{number} was merged, but {plan.Target} did not roll out with {plan.Description} within {options.RolloutTimeout.TotalMinutes:0.#} minutes");
        return new(ExecutionStatus.Created, $"pull request #{number} merged; waiting for {plan.Target} to roll out");
    }

    PullRequestStep End(Execution e, ExecutionStatus status, string message)
    {
        _polledAt.Remove(e.ProposalId);
        return new(status, message);
    }

    async Task<(Plan? Plan, string? Error)> PlanAsync(Proposal p, bool opening, CancellationToken ct) => p.ActionId == ActionCatalog.TightenRateLimit
        ? await PlanCutAsync(p, opening, ct) : await PlanRaiseAsync(p, opening, ct);

    async Task<(Plan?, string?)> PlanRaiseAsync(Proposal p, bool opening, CancellationToken ct)
    {
        var (raise, error) = LimitRaise.Resolve(p.Parameters, options.Targets(), capacity.Namespaces);
        if (raise is null) return (null, error);
        var current = await workloads.LimitsAsync(raise.Namespace, raise.Workload, ct);
        var refusal = !opening ? null : current is null ? $"the deployment {raise.Key} does not exist" : raise.NotARaise(current);
        return (new Plan(raise.Key, raise.ValuesPath, raise.Values, raise.Describe(), $"Raise {raise.Workload} limits: {raise.Describe()}",
            $"raises the limits of `{raise.Key}`. Requests stay as they are.",
            [.. raise.Values.Select(v => ($"{v.Key} limit", v.Key == "cpu" ? current?.Cpu : current?.Memory, v.Value))],
            refusal, current is not null && raise.IsLive(current)), null);
    }

    async Task<(Plan?, string?)> PlanCutAsync(Proposal p, bool opening, CancellationToken ct)
    {
        var targets = options.RateLimits.Targets();
        var (cut, error) = RateLimitCut.Resolve(p.Parameters, targets, capacity.Namespaces);
        if (cut is null) return (null, error);
        var current = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var name in cut.Names)
        {
            var reference = targets[name].Middleware.Split('/');
            current[name] = await rateLimits.RequestsPerMinuteAsync(reference[0], reference[1], ct);
        }
        var paths = string.Join(", ", cut.Names.SelectMany(n => targets[n].Paths).Select(path => $"`{path}`"));
        return (new Plan(cut.Target, options.RateLimits.ValuesPath, [.. cut.Names.Select(n => new KeyValuePair<string, string>(n, cut.Rate))],
            cut.Describe(), $"Tighten rate limit: {cut.Describe()}",
            $"lowers how many requests per minute one client address may send to {paths}. More requests get a 429, also from real customers who share an address.",
            [.. cut.Names.Select(n => ($"{n} requests per minute", current[n]?.ToString(System.Globalization.CultureInfo.InvariantCulture), cut.Rate))],
            opening ? cut.NotACut(current) : null, cut.IsLive(current)), null);
    }

    sealed record Plan(string Target, string ValuesPath, IReadOnlyList<KeyValuePair<string, string>> Values, string Description, string Title, string Effect,
        IReadOnlyList<(string Setting, string? Now, string New)> Rows, string? Refusal, bool IsLive);

    static ValuesChange Compose(Proposal p, Plan plan, string branch)
    {
        var rows = string.Join("\n", plan.Rows.Select(r => $"| {r.Setting} | {r.Now} | {r.New} |"));
        var body = $"""
            An approved ReapOps proposal {plan.Effect}

            | Setting | Running now | This change |
            |---|---|---|
            {rows}

            ReapOps does not merge pull requests: review this one and merge or close it.
            After the merge ReapOps watches the rollout and checks whether the incident improved. To undo it, revert this pull request.

            Incident: `{p.IncidentId}`
            Proposal hash: `{p.Hash}`
            """;
        return new ValuesChange(branch, plan.ValuesPath, plan.Values, plan.Title, body);
    }
}
