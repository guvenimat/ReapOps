using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReapOps.Application.GitOps;

namespace ReapOps.Infrastructure.GitOps;

public sealed partial class GitHubRepository : IGitOpsRepository, IDisposable
{
    readonly HttpClient _http;
    readonly GitOpsOptions _options;
    string? _email;

    public GitHubRepository(string? token, GitOpsOptions options, HttpMessageHandler handler)
    {
        _options = options;
        IsConfigured = !string.IsNullOrWhiteSpace(token);
        _http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ReapOps");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        if (IsConfigured) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token!.Trim());
    }

    public bool IsConfigured { get; }

    string Repo => $"repos/{_options.Repo}";
    string Contents => $"{Repo}/contents/{string.Join('/', _options.FilePath.Split('/').Select(Uri.EscapeDataString))}";

    public async Task<PullRequest?> FindAsync(string branch, CancellationToken ct)
    {
        var head = Uri.EscapeDataString($"{_options.Repo.Split('/')[0]}:{branch}");
        return await SendAsync(HttpMethod.Get, $"{Repo}/pulls?state=all&head={head}&base={Uri.EscapeDataString(_options.BaseBranch)}", null, ct)
            is JsonArray { Count: > 0 } found ? Parse(found[0]!) : null;
    }

    public async Task<PullRequest> GetAsync(int number, CancellationToken ct) =>
        Parse((await SendAsync(HttpMethod.Get, $"{Repo}/pulls/{number.ToString(CultureInfo.InvariantCulture)}", null, ct))!);

    public async Task<PullRequest> OpenAsync(ValuesChange change, CancellationToken ct)
    {
        if (Apply((await FileAsync(_options.BaseBranch, ct)).Text, change.ValuesPath, change.Values) is null)
            throw new GitOpsRefusedException($"{_options.FilePath} on {_options.BaseBranch} already has these values");

        if (await SendAsync(HttpMethod.Get, $"{Repo}/git/ref/heads/{change.Branch}", null, ct, notFoundIsNull: true) is null)
        {
            var head = (await SendAsync(HttpMethod.Get, $"{Repo}/git/ref/heads/{_options.BaseBranch}", null, ct))!["object"]!["sha"]!.GetValue<string>();
            await SendAsync(HttpMethod.Post, $"{Repo}/git/refs", new JsonObject { ["ref"] = $"refs/heads/{change.Branch}", ["sha"] = head }, ct);
        }
        var (text, sha) = await FileAsync(change.Branch, ct);
        if (Apply(text, change.ValuesPath, change.Values) is { } edited)
            await SendAsync(HttpMethod.Put, Contents, new JsonObject
            {
                ["message"] = change.Title,
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(edited)),
                ["sha"] = sha,
                ["branch"] = change.Branch,
                ["committer"] = new JsonObject { ["name"] = "ReapOps", ["email"] = await EmailAsync(ct) },
            }, ct);
        return Parse((await SendAsync(HttpMethod.Post, $"{Repo}/pulls", new JsonObject
        {
            ["title"] = change.Title,
            ["body"] = change.Body,
            ["head"] = change.Branch,
            ["base"] = _options.BaseBranch,
        }, ct))!);
    }

    public static string? Apply(string json, string valuesPath, IReadOnlyList<KeyValuePair<string, string>> values)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? throw new GitOpsRefusedException("the values file is not a JSON object");
        }
        catch (JsonException)
        {
            throw new GitOpsRefusedException("the values file is not valid JSON");
        }
        var node = root;
        foreach (var part in valuesPath.Split('.'))
        {
            if (node[part] is null) node[part] = new JsonObject();
            node = node[part] as JsonObject ?? throw new GitOpsRefusedException($"'{part}' in the values file is not an object");
        }
        var changed = false;
        foreach (var (key, value) in values)
        {
            if (node[key] is JsonValue v && v.TryGetValue<string>(out var current) && current == value) continue;
            node[key] = value;
            changed = true;
        }
        if (!changed) return null;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" })) root.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    async Task<(string Text, string Sha)> FileAsync(string branch, CancellationToken ct)
    {
        var file = (await SendAsync(HttpMethod.Get, $"{Contents}?ref={Uri.EscapeDataString(branch)}", null, ct))!;
        return (Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>().Replace("\n", ""))), file["sha"]!.GetValue<string>());
    }

    async Task<string> EmailAsync(CancellationToken ct)
    {
        if (_email is not null) return _email;
        var user = (await SendAsync(HttpMethod.Get, "user", null, ct))!;
        return _email = $"{user["id"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture)}+{user["login"]!.GetValue<string>()}@users.noreply.github.com";
    }

    static PullRequest Parse(JsonNode pr)
    {
        DateTime? mergedAt = pr["merged_at"]?.GetValue<string>() is { } at
            ? DateTime.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) : null;
        var state = mergedAt is not null ? PullRequestState.Merged
            : pr["state"]!.GetValue<string>() == "open" ? PullRequestState.Open : PullRequestState.Closed;
        return new PullRequest(pr["number"]!.GetValue<int>(), pr["html_url"]!.GetValue<string>(), state, mergedAt);
    }

    async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct, bool notFoundIsNull = false)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.IsSuccessStatusCode) return JsonNode.Parse(text);
        if (notFoundIsNull && res.StatusCode == HttpStatusCode.NotFound) return null;
        var message = $"GitHub returned {(int)res.StatusCode} for {method} {path.Split('?')[0]}: {Message(text)}";
        var limited = res.Headers.RetryAfter is not null
            || (res.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0");
        var refused = res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity;
        throw refused && !limited ? new GitOpsRefusedException(message) : new InvalidOperationException(message);
    }

    static string Message(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["message"]?.GetValue<string>() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "";
        }
    }

    public void Dispose() => _http.Dispose();
}
