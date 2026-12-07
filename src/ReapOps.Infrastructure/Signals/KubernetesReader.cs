using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReapOps.Application.Ports;
using ReapOps.Domain.Incidents;

namespace ReapOps.Infrastructure.Signals;

public sealed class KubernetesConnection : IDisposable
{
    const string ServiceAccount = "/var/run/secrets/kubernetes.io/serviceaccount";
    readonly HttpClient? _http;
    readonly string? _tokenPath;

    public KubernetesConnection(IConfiguration cfg)
    {
        if (cfg["Kubernetes:ApiUrl"] is { Length: > 0 } apiUrl)
        {
            _http = new HttpClient { BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(10) };
            return;
        }
        _tokenPath = cfg["Kubernetes:TokenPath"] ?? Path.Combine(ServiceAccount, "token");
        var caPath = cfg["Kubernetes:CaPath"] ?? Path.Combine(ServiceAccount, "ca.crt");
        var host = cfg["Kubernetes:Url"] ?? (Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") is { Length: > 0 } h
            ? $"https://{h}:{Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT")}" : null);
        if (host is null || !File.Exists(_tokenPath)) return;

        var handler = new HttpClientHandler();
        if (File.Exists(caPath))
        {
            var ca = X509CertificateLoader.LoadCertificateFromFile(caPath);
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(cert);
            };
        }
        _http = new HttpClient(handler) { BaseAddress = new Uri(host.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    public bool IsAvailable => _http is not null;

    public async Task<string?> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct, bool notFoundIsNull = false,
        string contentType = "application/merge-patch+json", bool conflictIsNull = false)
    {
        if (_http is null) throw new InvalidOperationException("No Kubernetes API: not running in a cluster and Kubernetes:ApiUrl is not set");
        using var req = new HttpRequestMessage(method, path);
        if (_tokenPath is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (await File.ReadAllTextAsync(_tokenPath, ct)).Trim());
        if (body is not null)
        {
            req.Content = new StringContent(body, System.Text.Encoding.UTF8);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }
        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (notFoundIsNull && res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (conflictIsNull && res.StatusCode == System.Net.HttpStatusCode.Conflict) return null;
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"Kubernetes API returned {(int)res.StatusCode} for {method} {path}: {Message(text)}");
        return text;
    }

    static string Message(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return body.Length > 200 ? body[..200] : body;
        }
    }

    public void Dispose() => _http?.Dispose();
}

public sealed class KubernetesReader(IConfiguration cfg) : IClusterReader, IRolloutReader, IDisposable
{
    readonly KubernetesConnection _k8s = new(cfg);

    public async Task<WorkloadSnapshot> SnapshotAsync(string @namespace, CancellationToken ct)
    {
        var hpas = await GetAsync($"apis/autoscaling/v2/namespaces/{@namespace}/horizontalpodautoscalers", ct);
        var pods = await GetAsync($"api/v1/namespaces/{@namespace}/pods", ct);
        return new WorkloadSnapshot(ParseAutoscalers(hpas), ParsePods(pods));
    }

    public async Task<IReadOnlyList<Rollout>> RolloutsAsync(string @namespace, CancellationToken ct) =>
        ParseReplicaSets(await GetAsync($"apis/apps/v1/namespaces/{@namespace}/replicasets", ct));

    async Task<string> GetAsync(string path, CancellationToken ct) => (await _k8s.SendAsync(HttpMethod.Get, path, null, ct))!;

    public static IReadOnlyList<AutoscalerState> ParseAutoscalers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<AutoscalerState>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var spec = item.GetProperty("spec");
            var status = item.GetProperty("status");
            list.Add(new AutoscalerState(
                item.GetProperty("metadata").GetProperty("name").GetString()!,
                Int(status, "currentReplicas"),
                spec.TryGetProperty("minReplicas", out var min) ? min.GetInt32() : 1,
                Int(spec, "maxReplicas"),
                Int(status, "desiredReplicas")));
        }
        return list;
    }

    public static IReadOnlyList<PodState> ParsePods(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<PodState>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var name = meta.GetProperty("name").GetString()!;
            var workload = meta.TryGetProperty("labels", out var labels) && labels.TryGetProperty("app.kubernetes.io/name", out var app)
                ? app.GetString()! : name;
            if (!item.GetProperty("status").TryGetProperty("containerStatuses", out var containers)) continue;
            foreach (var c in containers.EnumerateArray())
            {
                string? waiting = c.TryGetProperty("state", out var state) && state.TryGetProperty("waiting", out var w) && w.TryGetProperty("reason", out var wr)
                    ? wr.GetString() : null;
                string? terminated = null;
                DateTime? terminatedAt = null;
                if (c.TryGetProperty("lastState", out var last) && last.TryGetProperty("terminated", out var t))
                {
                    terminated = t.TryGetProperty("reason", out var tr) ? tr.GetString() : null;
                    terminatedAt = t.TryGetProperty("finishedAt", out var fa) && fa.TryGetDateTime(out var f) ? f.ToUniversalTime() : null;
                }
                list.Add(new PodState(name, workload, waiting, terminated, Int(c, "restartCount"), terminatedAt));
            }
        }
        return list;
    }

    public static IReadOnlyList<Rollout> ParseReplicaSets(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<Rollout>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var owner = meta.TryGetProperty("ownerReferences", out var owners)
                ? owners.EnumerateArray().FirstOrDefault(o => o.TryGetProperty("kind", out var k) && k.GetString() == "Deployment") : default;
            if (owner.ValueKind != JsonValueKind.Object) continue;
            var annotations = meta.TryGetProperty("annotations", out var a) ? a : default;
            if (!int.TryParse(Annotation(annotations, "deployment.kubernetes.io/revision"), out var revision)) continue;
            if (!meta.TryGetProperty("creationTimestamp", out var created) || !created.TryGetDateTime(out var createdAt)) continue;
            var template = item.GetProperty("spec").GetProperty("template");
            var images = template.TryGetProperty("spec", out var podSpec) && podSpec.TryGetProperty("containers", out var containers)
                ? containers.EnumerateArray().Select(c => c.TryGetProperty("image", out var i) ? i.GetString() ?? "" : "").Where(i => i.Length > 0).ToList()
                : [];
            var templateAnnotations = template.TryGetProperty("metadata", out var tm) && tm.TryGetProperty("annotations", out var ta) ? ta : default;
            DateTime? restartedAt = DateTime.TryParse(Annotation(templateAnnotations, "kubectl.kubernetes.io/restartedAt"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var restart) ? restart : null;
            var status = item.TryGetProperty("status", out var st) ? st : default;
            list.Add(new Rollout(owner.GetProperty("name").GetString()!, revision, createdAt.ToUniversalTime(), images,
                status.ValueKind == JsonValueKind.Object ? Int(status, "replicas") : 0,
                status.ValueKind == JsonValueKind.Object ? Int(status, "readyReplicas") : 0,
                Annotation(annotations, "kubernetes.io/change-cause"), restartedAt));
        }
        return list;
    }

    static string? Annotation(JsonElement annotations, string key) =>
        annotations.ValueKind == JsonValueKind.Object && annotations.TryGetProperty(key, out var v) ? v.GetString() : null;

    static int Int(JsonElement e, string property) => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    public void Dispose() => _k8s.Dispose();
}
