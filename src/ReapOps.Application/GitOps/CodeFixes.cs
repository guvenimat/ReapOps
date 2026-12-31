using System.Globalization;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.Diagnosis;
using ReapOps.Application.Ports;
using ReapOps.Domain.Agent;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.GitOps;

namespace ReapOps.Application.GitOps;

public sealed class CodeFixOptions
{
    public List<string> SourcePaths { get; set; } = [];
    public List<string> TestPaths { get; set; } = [];
    public List<string> DeniedSegments { get; set; } = [];
    public List<string> Extensions { get; set; } = [];
    public int MaxFiles { get; set; } = 5;
    public int MaxChangedLines { get; set; } = 200;
    public int MaxRepairs { get; set; } = 2;
    public int MaxSteps { get; set; } = 40;
    public int MaxTokens { get; set; } = 150_000;
    public int IntervalSeconds { get; set; } = 30;
    public TimeSpan CiTimeout { get; set; } = TimeSpan.FromMinutes(45);
    public TimeSpan DeployTimeout { get; set; } = TimeSpan.FromHours(24);

    public bool IsEnabled => SourcePaths.Count > 0 && TestPaths.Count > 0 && Extensions.Count > 0;

    public CodePolicy Policy() => new(SourcePaths, TestPaths, DeniedSegments, Extensions, MaxFiles, MaxChangedLines);
}

public sealed record BranchCommit(string Sha, string Message);

public sealed record CodeBranch(string BaseSha, IReadOnlyList<BranchCommit> Commits);

public enum CheckState { Pending, Passed, Failed }

public sealed record CheckResult(CheckState State, string Summary);

public interface ICodeRepository
{
    bool IsConfigured { get; }
    Task<string> BaseShaAsync(CancellationToken ct);
    Task<CodeBranch?> BranchAsync(string branch, CancellationToken ct);
    Task<IReadOnlyDictionary<string, string>> FilesAsync(string sha, Func<string, bool> wanted, CancellationToken ct);
    Task CommitAsync(string branch, string parentSha, bool createBranch, string message, IReadOnlyList<FileChange> changes, CancellationToken ct);
    Task<CheckResult> ChecksAsync(string sha, CancellationToken ct);
    Task<PullRequest?> FindAsync(string branch, CancellationToken ct);
    Task<PullRequest> GetAsync(int number, CancellationToken ct);
    Task<PullRequest> OpenAsync(string branch, string title, string body, CancellationToken ct);
}

public sealed record CodeFixRunResult(int Changed, IReadOnlyList<string> Errors);

public sealed class CodeFixes(ICodeRepository repository, CodeFixAgent agent, CodeFixOptions options, IExecutionReader executions, IExecutionStore store,
    IProposalReader proposals, IIncidentReader incidents, IDiagnosisReader diagnoses, IRolloutReader rollouts, MonitoringOptions monitoring,
    IExecutionGate gate, IClock clock)
{
    public const string Accepted = "approved; the agent is preparing a change";
    const string Trailer = "ReapOps-Proposal: ";
    const int MaxAttempts = 3;

    readonly Dictionary<Guid, int> _failures = [];

    public bool IsConfigured => options.IsEnabled && repository.IsConfigured && agent.IsConfigured;

    public async Task<CodeFixRunResult> RunAsync(CancellationToken ct)
    {
        var changed = 0;
        var errors = new List<string>();
        if (!IsConfigured || !await gate.IsExecutionEnabledAsync(ct)) return new(0, errors);
        foreach (var e in (await executions.OpenAsync(ct)).Where(e => e.Kind == ActionCatalog.CodeFix && e.Status == ExecutionStatus.Created))
        {
            PullRequestStep? step;
            try
            {
                step = await StepAsync(e, ct);
                _failures.Remove(e.ProposalId);
            }
            catch (GitOpsRefusedException ex) when (e.PullRequestUrl is null)
            {
                step = new(ExecutionStatus.Failed, ex.Message);
            }
            catch (Exception ex) when (ex is GitOpsRefusedException or HttpRequestException or InvalidOperationException or IOException
                || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                errors.Add($"proposal {e.ProposalId}: {ex.Message}");
                var failures = _failures[e.ProposalId] = _failures.GetValueOrDefault(e.ProposalId) + 1;
                if (e.PullRequestUrl is not null || failures < MaxAttempts) continue;
                _failures.Remove(e.ProposalId);
                step = new(ExecutionStatus.Failed, $"stopped after {MaxAttempts} errors in a row: {Redactor.Redact(ex.Message)}");
            }
            if (step is null || (step.Status == e.Status && step.Message == e.Message && step.Url == e.PullRequestUrl)) continue;
            await store.SaveAsync(e with
            {
                Status = step.Status, Message = step.Message, Target = step.Target ?? e.Target, PullRequestUrl = step.Url ?? e.PullRequestUrl, UpdatedAt = clock.UtcNow,
            }, ExecuteApprovedProposals.Actor, ct);
            changed++;
        }
        return new(changed, errors);
    }

    async Task<PullRequestStep?> StepAsync(Execution e, CancellationToken ct)
    {
        if (await proposals.GetAsync(e.ProposalId, ct) is not { Status: ProposalStatus.Approved } p || p.Hash != e.ProposalHash
            || Proposal.ComputeHash(p.IncidentId, p.ActionId, p.Parameters) != p.Hash)
            return new(ExecutionStatus.Failed, "integrity: the stored proposal no longer matches its hash");
        if (e.PullRequestUrl is { } url) return await FollowAsync(e, url, ct);

        var name = PullRequestExecutor.Branch(p.Hash);
        if (await repository.BranchAsync(name, ct) is not { Commits.Count: > 0 } branch) return await DraftAsync(p, name, null, null, ct);
        var head = branch.Commits[^1];
        var checks = await repository.ChecksAsync(head.Sha, ct);
        if (checks.State == CheckState.Pending)
            return clock.UtcNow - e.UpdatedAt > options.CiTimeout
                ? new(ExecutionStatus.Failed, $"CI did not finish on branch {name} within {options.CiTimeout.TotalMinutes:0.#} minutes") : null;
        if (branch.Commits.Any(c => !c.Message.Contains(Trailer + p.Hash[..12], StringComparison.Ordinal)))
            return new(ExecutionStatus.Failed, $"someone else pushed to branch {name}; ReapOps leaves it alone");
        if (checks.State == CheckState.Passed) return await PublishAsync(p, name, branch, ct);
        return branch.Commits.Count > options.MaxRepairs
            ? new(ExecutionStatus.Failed, $"CI still fails after {branch.Commits.Count} attempts; no pull request was opened, the work is on branch {name}")
            : await DraftAsync(p, name, branch, checks.Summary, ct);
    }

    async Task<PullRequestStep> DraftAsync(Proposal p, string name, CodeBranch? branch, string? failure, CancellationToken ct)
    {
        var policy = options.Policy();
        var baseSha = branch?.BaseSha ?? await repository.BaseShaAsync(ct);
        var original = await repository.FilesAsync(baseSha, policy.CanRead, ct);
        var current = branch is null ? original : await repository.FilesAsync(branch.Commits[^1].Sha, policy.CanRead, ct);
        var draft = await agent.RunAsync(await BriefAsync(p, branch, failure, ct), new CodeWorkspace(original, current, policy), ct);
        if (draft.Failure is { } reason) return new(ExecutionStatus.Failed, reason);
        if (!await gate.IsExecutionEnabledAsync(ct)) throw new InvalidOperationException("the kill switch was turned on while the change was prepared; it was not pushed");
        var message = $"{draft.Title}\n\n{draft.Explanation}\n\n{Trailer}{p.Hash[..12]}";
        await repository.CommitAsync(name, branch?.Commits[^1].Sha ?? baseSha, branch is null, message, draft.Changes, ct);
        var attempt = (branch?.Commits.Count ?? 0) + 1;
        return new(ExecutionStatus.Created,
            $"attempt {attempt} of {options.MaxRepairs + 1} pushed to branch {name}: {draft.Title}; waiting for CI", string.Join(", ", draft.Changes.Select(c => c.Path)));
    }

    async Task<string> BriefAsync(Proposal p, CodeBranch? branch, string? failure, CancellationToken ct)
    {
        var incident = await incidents.GetAsync(p.IncidentId, ct);
        var found = await diagnoses.ForIncidentAsync(p.IncidentId, ct);
        var diagnosis = (p.DiagnosisId is { } id ? found.FirstOrDefault(d => d.Id == id) : null) ?? found.MaxBy(d => d.CreatedAt);
        var evidence = diagnosis is null ? "none" : string.Join('\n', diagnosis.Evidence.Select(c => $"- {c.Statement}"));
        var repair = branch is null ? "" : $"""


            Your earlier change is already in the files, but CI failed. Correct it with a small further change.
            Earlier change:
            {branch.Commits[^1].Message}
            CI output:
            {failure}
            """;
        return $"""
            Approved task: {p.Parameters.GetValueOrDefault("summary")}

            {(incident is null ? "The incident is no longer stored." : DiagnoseIncident.Brief(incident))}

            Diagnosis: {diagnosis?.Summary ?? "none"}
            Root cause: {diagnosis?.RootCause ?? "unknown"}
            Evidence:
            {evidence}{repair}
            """;
    }

    async Task<PullRequestStep> PublishAsync(Proposal p, string name, CodeBranch branch, CancellationToken ct)
    {
        var pr = await repository.FindAsync(name, ct);
        if (pr is null)
        {
            var parts = branch.Commits.Select(c => c.Message.Split("\n\n", 2)).ToList();
            var explanations = string.Join("\n\n", parts.Select(m => m.Length > 1 ? m[1].Split(Trailer)[0].Trim() : ""));
            pr = await repository.OpenAsync(name, parts[0][0], $"""
                An approved ReapOps proposal asked its agent for this code change. **A language model wrote it**, so review it like code from a stranger.

                {explanations}

                CI passed on this branch before the pull request was opened ({branch.Commits.Count.ToString(CultureInfo.InvariantCulture)} commit(s)).
                ReapOps does not merge pull requests. After the merge it waits for a new rollout and checks whether the incident improved.
                To undo the change, revert this pull request.

                Incident: `{p.IncidentId}`
                Proposal hash: `{p.Hash}`
                """, ct);
        }
        return new(ExecutionStatus.Created, $"CI passed; pull request #{pr.Number} is ready for review, a person has to merge it", null, pr.Url);
    }

    async Task<PullRequestStep?> FollowAsync(Execution e, string url, CancellationToken ct)
    {
        if (!int.TryParse(url[(url.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return new(ExecutionStatus.Failed, $"'{url}' is not a pull request address");
        var pr = await repository.GetAsync(number, ct);
        if (pr.State == PullRequestState.Open) return null;
        if (pr.State == PullRequestState.Closed) return new(ExecutionStatus.Rejected, $"pull request #{number} was closed without merging");
        var mergedAt = pr.MergedAt ?? e.UpdatedAt;
        var service = (await incidents.GetAsync(e.IncidentId, ct))?.Fingerprint.Service;
        if (monitoring.Services.FirstOrDefault(s => s.Name == service) is not { Namespace: { } ns } monitored)
            return new(ExecutionStatus.Failed, $"pull request #{number} was merged, but its service is no longer monitored");
        var rollout = (await rollouts.RolloutsAsync(ns, ct))
            .Where(r => r.CreatedAt > mergedAt && (r.Workload == monitored.Workload || e.Target?.Contains(r.Workload, StringComparison.OrdinalIgnoreCase) == true)
                && r.Replicas > 0 && r.ReadyReplicas >= r.Replicas).MinBy(r => r.CreatedAt);
        if (rollout is not null)
            return new(ExecutionStatus.Applied, $"pull request #{number} merged; {rollout.Workload} rolled out after the merge (revision {rollout.Revision})");
        return clock.UtcNow - mergedAt > options.DeployTimeout
            ? new(ExecutionStatus.Failed, $"pull request #{number} was merged, but no new rollout appeared within {options.DeployTimeout.TotalHours:0.#} hours")
            : new(ExecutionStatus.Created, $"pull request #{number} merged; waiting for a new rollout");
    }
}
