using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ReapOps.Application.GitOps;
using ReapOps.Domain.Agent;
using ReapOps.Domain.GitOps;

namespace ReapOps.Infrastructure.GitOps;

public sealed partial class GitHubRepository : ICodeRepository
{
    const int MaxFileBytes = 256 * 1024;
    const long MaxTotalBytes = 24 * 1024 * 1024;
    const int MaxLogBytes = 4 * 1024 * 1024;
    const int MaxSummary = 6000;

    public async Task<string> BaseShaAsync(CancellationToken ct) =>
        (await SendAsync(HttpMethod.Get, $"{Repo}/git/ref/heads/{_options.BaseBranch}", null, ct))!["object"]!["sha"]!.GetValue<string>();

    public async Task<CodeBranch?> BranchAsync(string branch, CancellationToken ct)
    {
        if (await SendAsync(HttpMethod.Get, $"{Repo}/git/ref/heads/{branch}", null, ct, notFoundIsNull: true) is null) return null;
        var compare = (await SendAsync(HttpMethod.Get, $"{Repo}/compare/{Uri.EscapeDataString(_options.BaseBranch)}...{Uri.EscapeDataString(branch)}", null, ct))!;
        return new CodeBranch(compare["merge_base_commit"]!["sha"]!.GetValue<string>(), [.. compare["commits"]!.AsArray()
            .Select(c => new BranchCommit(c!["sha"]!.GetValue<string>(), c["commit"]!["message"]!.GetValue<string>()))]);
    }

    public async Task<IReadOnlyDictionary<string, string>> FilesAsync(string sha, Func<string, bool> wanted, CancellationToken ct)
    {
        using var res = await _http.GetAsync($"{Repo}/tarball/{sha}", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"GitHub returned {(int)res.StatusCode} for the source archive");
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        return await ReadArchiveAsync(body, wanted, ct);
    }

    public static async Task<IReadOnlyDictionary<string, string>> ReadArchiveAsync(Stream archive, Func<string, bool> wanted, CancellationToken ct)
    {
        await using var unzipped = new GZipStream(archive, CompressionMode.Decompress);
        await using var tar = new TarReader(unzipped);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var total = 0L;
        while (await tar.GetNextEntryAsync(false, ct) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is not { } data) continue;
            var slash = entry.Name.IndexOf('/');
            var path = slash < 0 ? "" : entry.Name[(slash + 1)..];
            if (entry.Length > MaxFileBytes || !wanted(path)) continue;
            if ((total += entry.Length) > MaxTotalBytes) throw new GitOpsRefusedException("the source is larger than the agent may load");
            using var reader = new StreamReader(data, new UTF8Encoding(false), false);
            files[path] = await reader.ReadToEndAsync(ct);
        }
        return files;
    }

    public async Task CommitAsync(string branch, string parentSha, bool createBranch, string message, IReadOnlyList<FileChange> changes, CancellationToken ct)
    {
        var parent = (await SendAsync(HttpMethod.Get, $"{Repo}/git/commits/{parentSha}", null, ct))!;
        var entries = new JsonArray();
        foreach (var c in changes)
            entries.Add((JsonNode)new JsonObject { ["path"] = c.Path, ["mode"] = "100644", ["type"] = "blob", ["content"] = c.Content });
        var tree = (await SendAsync(HttpMethod.Post, $"{Repo}/git/trees", new JsonObject
        {
            ["base_tree"] = parent["tree"]!["sha"]!.GetValue<string>(),
            ["tree"] = entries,
        }, ct))!["sha"]!.GetValue<string>();
        var commit = (await SendAsync(HttpMethod.Post, $"{Repo}/git/commits", new JsonObject
        {
            ["message"] = message,
            ["tree"] = tree,
            ["parents"] = new JsonArray((JsonNode)parentSha),
            ["author"] = new JsonObject { ["name"] = "ReapOps", ["email"] = await EmailAsync(ct) },
        }, ct))!["sha"]!.GetValue<string>();
        if (createBranch) await SendAsync(HttpMethod.Post, $"{Repo}/git/refs", new JsonObject { ["ref"] = $"refs/heads/{branch}", ["sha"] = commit }, ct);
        else await SendAsync(HttpMethod.Patch, $"{Repo}/git/refs/heads/{branch}", new JsonObject { ["sha"] = commit, ["force"] = false }, ct);
    }

    public async Task<CheckResult> ChecksAsync(string sha, CancellationToken ct)
    {
        var runs = (await SendAsync(HttpMethod.Get, $"{Repo}/commits/{sha}/check-runs?per_page=100", null, ct))!["check_runs"]!.AsArray();
        if (runs.Count == 0 || runs.Any(r => r!["status"]!.GetValue<string>() != "completed")) return new CheckResult(CheckState.Pending, "");
        var failed = runs.Where(r => r!["conclusion"]?.GetValue<string>() is not ("success" or "neutral" or "skipped")).ToList();
        if (failed.Count == 0) return new CheckResult(CheckState.Passed, "");
        var summary = new StringBuilder();
        foreach (var run in failed.Take(3))
        {
            var id = run!["id"]!.GetValue<long>().ToString(System.Globalization.CultureInfo.InvariantCulture);
            summary.Append(run["name"]!.GetValue<string>()).Append(":\n").Append(await FailureAsync(id, ct)).Append("\n\n");
        }
        var text = Redactor.Redact(summary.ToString().Trim());
        return new CheckResult(CheckState.Failed, text.Length > MaxSummary ? text[..MaxSummary] : text);
    }

    async Task<string> FailureAsync(string jobId, CancellationToken ct)
    {
        using var res = await _http.GetAsync($"{Repo}/actions/jobs/{jobId}/logs", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) return $"(the log could not be read: GitHub returned {(int)res.StatusCode})";
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var buffer = new char[MaxLogBytes];
        var read = await reader.ReadBlockAsync(buffer, ct);
        return FailureLines(new string(buffer, 0, read));
    }

    public static string FailureLines(string log)
    {
        var lines = log.ReplaceLineEndings("\n").Split('\n').Select(l => l.Length > 29 && l[10] == 'T' && l[28] == ' ' ? l[29..] : l).ToList();
        var keep = new SortedSet<int>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Contains("error", StringComparison.OrdinalIgnoreCase) && !lines[i].Contains("[FAIL]", StringComparison.Ordinal)) continue;
            var after = lines[i].Contains("[FAIL]", StringComparison.Ordinal) ? 12 : 0;
            for (var j = i; j <= Math.Min(lines.Count - 1, i + after); j++) keep.Add(j);
        }
        var found = keep.Select(i => lines[i].TrimEnd()).Where(l => l.Length > 0).Distinct().Take(60).ToList();
        return found.Count > 0 ? string.Join('\n', found) : string.Join('\n', lines.TakeLast(30));
    }

    public async Task<PullRequest> OpenAsync(string branch, string title, string body, CancellationToken ct) =>
        Parse((await SendAsync(HttpMethod.Post, $"{Repo}/pulls", new JsonObject
        {
            ["title"] = title,
            ["body"] = body,
            ["head"] = branch,
            ["base"] = _options.BaseBranch,
        }, ct))!);
}
