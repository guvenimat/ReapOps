using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Ports;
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

public sealed class GitOpsOptions
{
    public string Repo { get; set; } = "";
    public string BaseBranch { get; set; } = "main";
    public string FilePath { get; set; } = "";
    public TimeSpan RolloutTimeout { get; set; } = TimeSpan.FromMinutes(30);
    public int PollSeconds { get; set; } = 60;
    public Dictionary<string, GitOpsWorkload> Workloads { get; set; } = [];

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

public sealed record PullRequestStep(ExecutionStatus Status, string Message, string? Target = null, string? Url = null);

public sealed class PullRequestExecutor(IGitOpsRepository repository, IWorkloadLimitsReader workloads, GitOpsOptions options, CapacityOptions capacity,
    IProposalReader proposals, IClock clock)
{
    readonly Dictionary<Guid, DateTime> _polledAt = [];

    public bool IsConfigured => options.IsEnabled && repository.IsConfigured;

    public static string Branch(string proposalHash) => $"reapops/p-{proposalHash[..12]}";

    public async Task<PullRequestStep> OpenAsync(Proposal p, CancellationToken ct)
    {
        var (raise, error) = LimitRaise.Resolve(p.Parameters, options.Targets(), capacity.Namespaces);
        if (raise is null) return new(ExecutionStatus.Failed, error!);
        try
        {
            var branch = Branch(p.Hash);
            if (await repository.FindAsync(branch, ct) is { } existing)
                return new(ExecutionStatus.Created, $"pull request #{existing.Number} already existed", raise.Key, existing.Url);
            if (await workloads.LimitsAsync(raise.Namespace, raise.Workload, ct) is not { } current)
                return new(ExecutionStatus.Failed, $"the deployment {raise.Key} does not exist", raise.Key);
            if (raise.NotARaise(current) is { } reason) return new(ExecutionStatus.Failed, reason, raise.Key);
            var pr = await repository.OpenAsync(Compose(p, raise, current, branch), ct);
            return new(ExecutionStatus.Created, $"pull request #{pr.Number} opened: {raise.Describe()}; a person has to merge it", raise.Key, pr.Url);
        }
        catch (GitOpsRefusedException ex)
        {
            return new(ExecutionStatus.Failed, ex.Message, raise.Key);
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
        var (raise, error) = LimitRaise.Resolve(p.Parameters, options.Targets(), capacity.Namespaces);
        if (raise is null) return End(e, ExecutionStatus.Failed, $"pull request #{number} was merged, but its target can no longer be checked: {error}");
        if (await workloads.LimitsAsync(raise.Namespace, raise.Workload, ct) is { } current && raise.IsLive(current))
            return End(e, ExecutionStatus.Applied, $"pull request #{number} merged and rolled out: {raise.Describe()}");
        if (now - (pr.MergedAt ?? e.UpdatedAt) > options.RolloutTimeout)
            return End(e, ExecutionStatus.Failed,
                $"pull request #{number} was merged, but {raise.Key} did not roll out with {raise.Describe()} within {options.RolloutTimeout.TotalMinutes:0.#} minutes");
        return new(ExecutionStatus.Created, $"pull request #{number} merged; waiting for {raise.Key} to roll out");
    }

    PullRequestStep End(Execution e, ExecutionStatus status, string message)
    {
        _polledAt.Remove(e.ProposalId);
        return new(status, message);
    }

    static ValuesChange Compose(Proposal p, LimitRaise raise, WorkloadLimits current, string branch)
    {
        var rows = string.Join("\n", raise.Values.Select(v => $"| {v.Key} limit | {(v.Key == "cpu" ? current.Cpu : current.Memory)} | {v.Value} |"));
        var body = $"""
            An approved ReapOps proposal raises the limits of `{raise.Key}`.

            | Setting | Running now | This change |
            |---|---|---|
            {rows}

            Requests stay as they are. ReapOps does not merge pull requests: review this one and merge or close it.
            After the merge ReapOps watches the rollout and checks whether the incident improved. To undo it, revert this pull request.

            Incident: `{p.IncidentId}`
            Proposal hash: `{p.Hash}`
            """;
        return new ValuesChange(branch, raise.ValuesPath, raise.Values, $"Raise {raise.Workload} limits: {raise.Describe()}", body);
    }
}
