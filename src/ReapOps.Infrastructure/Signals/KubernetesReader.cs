using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReapOps.Application.GitOps;
using ReapOps.Application.Nodes;
using ReapOps.Application.Ports;
using ReapOps.Application.Topology;
using ReapOps.Domain.GitOps;
using ReapOps.Domain.Topology;
using ReapOps.Domain.Nodes;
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

public sealed partial class KubernetesReader(IConfiguration cfg) : IClusterReader, IRolloutReader, INodeReader, ITopologyReader, IWorkloadLimitsReader, IPodLogReader, IRateLimitReader, IDisposable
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

    public async Task<IReadOnlyList<NodeState>> NodesAsync(CancellationToken ct) => ParseNodes(await GetAsync("api/v1/nodes", ct));

    public async Task<IReadOnlyList<PodPlacement>> PlacementsAsync(string @namespace, CancellationToken ct) =>
        ParsePlacements(await GetAsync($"api/v1/namespaces/{@namespace}/pods", ct));

    public static IReadOnlyList<NodeState> ParseNodes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<NodeState>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var name = item.GetProperty("metadata").GetProperty("name").GetString()!;
            var spec = item.TryGetProperty("spec", out var sp) ? sp : default;
            var status = item.GetProperty("status");
            var conditions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (status.TryGetProperty("conditions", out var cs))
                foreach (var c in cs.EnumerateArray())
                    conditions[c.GetProperty("type").GetString()!] = c.TryGetProperty("status", out var st) ? st.GetString() ?? "Unknown" : "Unknown";
            var taints = spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("taints", out var ts)
                ? ts.EnumerateArray().Select(t => $"{Text(t, "key")}{(Text(t, "value") is { Length: > 0 } v ? "=" + v : "")}:{Text(t, "effect")}").ToList()
                : [];
            var info = status.TryGetProperty("nodeInfo", out var ni) ? ni : default;
            list.Add(new NodeState(name, conditions, Res(status, "capacity"), Res(status, "allocatable"), Text(info, "kubeletVersion") ?? "",
                Text(info, "osImage") ?? "", Text(info, "kernelVersion") ?? "", taints,
                spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("unschedulable", out var u) && u.ValueKind == JsonValueKind.True));
        }
        return list;
    }

    public static IReadOnlyList<PodPlacement> ParsePlacements(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<PodPlacement>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var name = meta.GetProperty("name").GetString()!;
            var ns = meta.TryGetProperty("namespace", out var n) ? n.GetString()! : "";
            var spec = item.GetProperty("spec");
            var status = item.TryGetProperty("status", out var st) ? st : default;
            var requests = Resources.Zero;
            if (spec.TryGetProperty("containers", out var containers))
                foreach (var c in containers.EnumerateArray())
                    if (c.TryGetProperty("resources", out var r) && r.TryGetProperty("requests", out var rq))
                        requests += new Resources(Quantity.CpuMillis(Text(rq, "cpu")), Quantity.Bytes(Text(rq, "memory")));
            var reason = Text(status, "reason");
            if (reason is null && status.ValueKind == JsonValueKind.Object && status.TryGetProperty("conditions", out var conds))
                reason = conds.EnumerateArray().Where(c => Text(c, "type") == "PodScheduled" && Text(c, "status") == "False")
                    .Select(c => Text(c, "reason")).FirstOrDefault();
            list.Add(new PodPlacement(ns, name, Owner(meta, name), Text(spec, "nodeName"), Text(status, "phase") ?? "Unknown", requests, reason));
        }
        return list;
    }

    static string Owner(JsonElement meta, string pod)
    {
        if (meta.TryGetProperty("ownerReferences", out var owners))
            foreach (var o in owners.EnumerateArray())
            {
                var owner = Text(o, "name") ?? "";
                if (Text(o, "kind") == "ReplicaSet" && owner.LastIndexOf('-') is var dash and > 0) return owner[..dash];
                if (owner.Length > 0) return owner;
            }
        return meta.TryGetProperty("labels", out var labels) && Text(labels, "app.kubernetes.io/name") is { } app ? app : pod;
    }

    static Resources Res(JsonElement status, string name) => status.TryGetProperty(name, out var r)
        ? new Resources(Quantity.CpuMillis(Text(r, "cpu")), Quantity.Bytes(Text(r, "memory"))) : Resources.Zero;

    static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async Task<IReadOnlyList<WorkloadState>> WorkloadsAsync(string @namespace, CancellationToken ct) =>
    [
        .. ParseWorkloads(await GetAsync($"apis/apps/v1/namespaces/{@namespace}/deployments", ct), "Deployment"),
        .. ParseWorkloads(await GetAsync($"apis/apps/v1/namespaces/{@namespace}/statefulsets", ct), "StatefulSet"),
    ];

    public async Task<IReadOnlyList<HpaInfo>> AutoscalersAsync(string @namespace, CancellationToken ct) =>
        ParseHpaInfo(await GetAsync($"apis/autoscaling/v2/namespaces/{@namespace}/horizontalpodautoscalers", ct));

    public async Task<WorkloadLimits?> LimitsAsync(string @namespace, string workload, CancellationToken ct) =>
        await _k8s.SendAsync(HttpMethod.Get, $"apis/apps/v1/namespaces/{@namespace}/deployments/{workload}", null, ct, notFoundIsNull: true) is { } json
            ? ParseLimits(json) : null;

    public async Task<int?> RequestsPerMinuteAsync(string @namespace, string middleware, CancellationToken ct) =>
        await _k8s.SendAsync(HttpMethod.Get, $"apis/traefik.io/v1alpha1/namespaces/{@namespace}/middlewares/{middleware}", null, ct, notFoundIsNull: true) is { } json
            ? ParseRequestsPerMinute(json) : null;

    public static int? ParseRequestsPerMinute(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.GetProperty("spec").TryGetProperty("rateLimit", out var limit) || Int(limit, "average") is not (> 0 and var average)) return null;
        var seconds = 1.0;
        if (limit.TryGetProperty("period", out var period))
            seconds = period.ValueKind == JsonValueKind.Number ? period.GetDouble() : Seconds(period.GetString() ?? "");
        return seconds > 0 ? (int)Math.Round(average * 60 / seconds) : null;
    }

    static double Seconds(string duration)
    {
        if (double.TryParse(duration, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var plain)) return plain;
        var total = 0.0;
        foreach (System.Text.RegularExpressions.Match m in DurationPart().Matches(duration))
            total += double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
                * m.Groups[2].Value switch { "h" => 3600, "m" => 60, "ms" => 0.001, _ => 1 };
        return total;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(\d+(?:\.\d+)?)(ms|h|m|s)")]
    private static partial System.Text.RegularExpressions.Regex DurationPart();

    public static WorkloadLimits ParseLimits(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var meta = doc.RootElement.GetProperty("metadata");
        var spec = doc.RootElement.GetProperty("spec");
        var name = Text(meta, "name");
        var containers = spec.GetProperty("template").GetProperty("spec").GetProperty("containers").EnumerateArray().ToList();
        var container = containers.FirstOrDefault(c => Text(c, "name") == name);
        if (container.ValueKind != JsonValueKind.Object)
            container = containers.Count == 1 ? containers[0]
                : throw new InvalidOperationException($"No container of {name} is named after it, so its limits are ambiguous");
        var limits = container.TryGetProperty("resources", out var r) && r.TryGetProperty("limits", out var l) ? l : default;
        string? Limit(string key) => limits.ValueKind == JsonValueKind.Object ? Text(limits, key) : null;
        var wanted = spec.TryGetProperty("replicas", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 1;
        var rolledOut = doc.RootElement.TryGetProperty("status", out var status) && Int(status, "observedGeneration") >= Int(meta, "generation")
            && Int(status, "updatedReplicas") >= wanted && Int(status, "replicas") == Int(status, "updatedReplicas")
            && Int(status, "availableReplicas") >= wanted;
        return new WorkloadLimits(Limit("cpu"), Limit("memory"), rolledOut);
    }

    public static IReadOnlyList<WorkloadState> ParseWorkloads(string json, string kind)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<WorkloadState>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var spec = item.GetProperty("spec");
            var status = item.TryGetProperty("status", out var st) ? st : default;
            var images = spec.TryGetProperty("template", out var t) && t.TryGetProperty("spec", out var ps) && ps.TryGetProperty("containers", out var cs)
                ? cs.EnumerateArray().Select(c => Text(c, "image") ?? "").Where(i => i.Length > 0).ToList()
                : [];
            list.Add(new WorkloadState(Text(meta, "namespace") ?? "", meta.GetProperty("name").GetString()!, kind,
                spec.TryGetProperty("replicas", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : 1,
                status.ValueKind == JsonValueKind.Object ? Int(status, "readyReplicas") : 0, images));
        }
        return list;
    }

    public static IReadOnlyList<HpaInfo> ParseHpaInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<HpaInfo>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var spec = item.GetProperty("spec");
            var status = item.TryGetProperty("status", out var st) ? st : default;
            var annotations = meta.TryGetProperty("annotations", out var a) ? a : default;
            int? original = int.TryParse(Annotation(annotations, "ops.reapops.dev/original-max-replicas"), out var o) ? o : null;
            list.Add(new HpaInfo(meta.GetProperty("name").GetString()!,
                spec.TryGetProperty("scaleTargetRef", out var target) ? Text(target, "name") ?? "" : "",
                spec.TryGetProperty("minReplicas", out var min) ? min.GetInt32() : 1, Int(spec, "maxReplicas"),
                status.ValueKind == JsonValueKind.Object ? Int(status, "currentReplicas") : 0,
                status.ValueKind == JsonValueKind.Object ? Int(status, "desiredReplicas") : 0, original));
        }
        return list;
    }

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

    const int MaxLogBytes = 512 * 1024;

    public async Task<IReadOnlyList<ContainerRun>> ContainersAsync(string @namespace, string pod, CancellationToken ct) =>
        ParseContainers(await GetAsync($"api/v1/namespaces/{@namespace}/pods/{pod}", ct));

    public Task<string> LogAsync(string @namespace, string pod, string container, bool previous, int lines, CancellationToken ct) =>
        GetAsync($"api/v1/namespaces/{@namespace}/pods/{pod}/log?container={Uri.EscapeDataString(container)}&tailLines={lines}&limitBytes={MaxLogBytes}{(previous ? "&previous=true" : "")}", ct);

    public static IReadOnlyList<ContainerRun> ParseContainers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<ContainerRun>();
        if (!doc.RootElement.TryGetProperty("status", out var status)) return list;
        foreach (var (key, init) in new[] { ("initContainerStatuses", true), ("containerStatuses", false) })
        {
            if (!status.TryGetProperty(key, out var containers)) continue;
            foreach (var c in containers.EnumerateArray())
            {
                JsonElement Ended(string state) => c.TryGetProperty(state, out var s) && s.TryGetProperty("terminated", out var t) ? t : default;
                var now = Ended("state");
                if (init && now.ValueKind == JsonValueKind.Object && Int(now, "exitCode") == 0) continue;
                var last = Ended("lastState") is { ValueKind: JsonValueKind.Object } previous ? previous : now;
                var ended = last.ValueKind == JsonValueKind.Object;
                list.Add(new ContainerRun(Text(c, "name") ?? "", Int(c, "restartCount"), Text(last, "reason"), ended ? Int(last, "exitCode") : null));
            }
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
