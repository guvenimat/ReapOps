using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReapOps.Application.Capacity;
using ReapOps.Domain.Capacity;
using ReapOps.Infrastructure.Signals;

namespace ReapOps.Infrastructure.Capacity;

public sealed class KubernetesCapacityClient(IConfiguration cfg) : ICapacityReader, ICapacityWriter, ICapacityOverrideCreator, IDisposable
{
    public const string Group = "ops.reapops.dev";
    public const string Version = "v1alpha1";
    public const string Plural = "capacityoverrides";

    readonly KubernetesConnection _k8s = new(cfg);

    static string OverridesPath(string ns) => $"apis/{Group}/{Version}/namespaces/{ns}/{Plural}";
    static string HpaPath(string ns, string name) => $"apis/autoscaling/v2/namespaces/{ns}/horizontalpodautoscalers/{name}";

    public async Task<IReadOnlyList<CapacityOverride>> OverridesAsync(string @namespace, CancellationToken ct) =>
        ParseOverrides((await _k8s.SendAsync(HttpMethod.Get, OverridesPath(@namespace), null, ct))!);

    public async Task<CapacityOverride?> OverrideAsync(string @namespace, string name, CancellationToken ct)
    {
        if (await _k8s.SendAsync(HttpMethod.Get, $"{OverridesPath(@namespace)}/{name}", null, ct, notFoundIsNull: true) is not { } json) return null;
        using var doc = JsonDocument.Parse(json);
        return ParseOverride(doc.RootElement);
    }

    public async Task<bool> CreateAsync(CapacityOverride o, CancellationToken ct) =>
        await _k8s.SendAsync(HttpMethod.Post, OverridesPath(o.Namespace), CreateBody(o), ct, contentType: "application/json", conflictIsNull: true) is not null;

    public async Task<bool> DeleteAsync(string @namespace, string name, CancellationToken ct) =>
        await _k8s.SendAsync(HttpMethod.Delete, $"{OverridesPath(@namespace)}/{name}", null, ct, notFoundIsNull: true) is not null;

    public static string CreateBody(CapacityOverride o) => Json(w =>
    {
        w.WriteString("apiVersion", $"{Group}/{Version}");
        w.WriteString("kind", "CapacityOverride");
        w.WriteStartObject("metadata");
        w.WriteString("name", o.Name);
        w.WriteString("namespace", o.Namespace);
        w.WriteStartObject("labels");
        w.WriteString("app.kubernetes.io/managed-by", "reapops-executor");
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteStartObject("spec");
        w.WriteString("target", o.Spec.Target);
        w.WriteNumber("maxReplicas", o.Spec.MaxReplicas);
        Time(w, "expiresAt", o.Spec.ExpiresAt);
        if (o.Spec.ProposalId is not null) w.WriteString("proposalId", o.Spec.ProposalId);
        if (o.Spec.ProposalHash is not null) w.WriteString("proposalHash", o.Spec.ProposalHash);
        w.WriteStartArray("approvedBy");
        foreach (var by in o.Spec.ApprovedBy) w.WriteStringValue(by);
        w.WriteEndArray();
        if (o.Spec.Reason is not null) w.WriteString("reason", o.Spec.Reason);
        w.WriteEndObject();
    });

    public async Task<HpaState?> HpaAsync(string @namespace, string name, CancellationToken ct) =>
        await _k8s.SendAsync(HttpMethod.Get, HpaPath(@namespace, name), null, ct, notFoundIsNull: true) is { } json ? ParseHpa(json) : null;

    public Task ApplyAsync(HpaState hpa, int maxReplicas, string overrideRef, CancellationToken ct) =>
        _k8s.SendAsync(HttpMethod.Patch, HpaPath(hpa.Namespace, hpa.Name), HpaPatch(maxReplicas, hpa.MaxReplicas, overrideRef), ct);

    public Task RestoreAsync(HpaState hpa, int originalMaxReplicas, CancellationToken ct) =>
        _k8s.SendAsync(HttpMethod.Patch, HpaPath(hpa.Namespace, hpa.Name), HpaPatch(originalMaxReplicas, null, null), ct);

    public Task ClearAnnotationsAsync(HpaState hpa, CancellationToken ct) =>
        _k8s.SendAsync(HttpMethod.Patch, HpaPath(hpa.Namespace, hpa.Name), AnnotationsCleared(), ct, notFoundIsNull: true);

    public static string AnnotationsCleared() => Json(w =>
    {
        w.WriteStartObject("metadata");
        w.WriteStartObject("annotations");
        w.WriteNull(HpaState.OriginalAnnotation);
        w.WriteNull(HpaState.OverrideRefAnnotation);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    public Task SetStatusAsync(CapacityOverride o, OverrideStatus status, CancellationToken ct) =>
        _k8s.SendAsync(HttpMethod.Patch, $"{OverridesPath(o.Namespace)}/{o.Name}/status", StatusPatch(status), ct, notFoundIsNull: true);

    public Task SetFinalizerAsync(CapacityOverride o, bool present, CancellationToken ct)
    {
        var finalizers = o.Finalizers.Where(f => f != CapacityOverride.Finalizer).ToList();
        if (present) finalizers.Add(CapacityOverride.Finalizer);
        return _k8s.SendAsync(HttpMethod.Patch, $"{OverridesPath(o.Namespace)}/{o.Name}", Json(w =>
        {
            w.WriteStartObject("metadata");
            w.WriteStartArray("finalizers");
            foreach (var f in finalizers) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteEndObject();
        }), ct, notFoundIsNull: true);
    }

    public static string HpaPatch(int maxReplicas, int? original, string? overrideRef) => Json(w =>
    {
        w.WriteStartObject("metadata");
        w.WriteStartObject("annotations");
        if (original is { } o) w.WriteString(HpaState.OriginalAnnotation, o.ToString(CultureInfo.InvariantCulture));
        else w.WriteNull(HpaState.OriginalAnnotation);
        if (overrideRef is not null) w.WriteString(HpaState.OverrideRefAnnotation, overrideRef);
        else w.WriteNull(HpaState.OverrideRefAnnotation);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteStartObject("spec");
        w.WriteNumber("maxReplicas", maxReplicas);
        w.WriteEndObject();
    });

    public static string StatusPatch(OverrideStatus s) => Json(w =>
    {
        w.WriteStartObject("status");
        w.WriteString("phase", s.Phase.ToString());
        if (s.OriginalMaxReplicas is { } o) w.WriteNumber("originalMaxReplicas", o);
        else w.WriteNull("originalMaxReplicas");
        Time(w, "appliedAt", s.AppliedAt);
        Time(w, "restoredAt", s.RestoredAt);
        if (s.Message is not null) w.WriteString("message", s.Message);
        else w.WriteNull("message");
        w.WriteEndObject();
    });

    static void Time(Utf8JsonWriter w, string name, DateTime? value)
    {
        if (value is { } v) w.WriteString(name, v.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        else w.WriteNull(name);
    }

    static string Json(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static IReadOnlyList<CapacityOverride> ParseOverrides(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<CapacityOverride>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray()) list.Add(ParseOverride(item));
        return list;
    }

    static CapacityOverride ParseOverride(JsonElement item)
    {
        var meta = item.GetProperty("metadata");
        var spec = item.TryGetProperty("spec", out var sp) ? sp : default;
        var finalizers = meta.TryGetProperty("finalizers", out var f) ? f.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
        var approvedBy = Prop(spec, "approvedBy") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
        OverrideStatus? status = null;
        if (item.TryGetProperty("status", out var st) && Str(st, "phase") is { } phase && Enum.TryParse<OverridePhase>(phase, true, out var p))
            status = new OverrideStatus(p, Int(st, "originalMaxReplicas"), Date(st, "appliedAt"), Date(st, "restoredAt"), Str(st, "message"));
        return new CapacityOverride(meta.GetProperty("namespace").GetString()!, meta.GetProperty("name").GetString()!,
            new OverrideSpec(Str(spec, "target") ?? "", Int(spec, "maxReplicas") ?? 0, Date(spec, "expiresAt"), Str(spec, "proposalId"),
                Str(spec, "proposalHash"), approvedBy, Str(spec, "reason")),
            status, meta.TryGetProperty("deletionTimestamp", out _), finalizers);
    }

    public static HpaState ParseHpa(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var meta = doc.RootElement.GetProperty("metadata");
        var annotations = meta.TryGetProperty("annotations", out var a) ? a : default;
        var original = Str(annotations, HpaState.OriginalAnnotation) is { } o && int.TryParse(o, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
        return new HpaState(meta.GetProperty("namespace").GetString()!, meta.GetProperty("name").GetString()!,
            Int(doc.RootElement.GetProperty("spec"), "maxReplicas") ?? 0, original, Str(annotations, HpaState.OverrideRefAnnotation),
            Prop(doc.RootElement.GetProperty("spec"), "scaleTargetRef") is { } target ? Str(target, "name") : null);
    }

    static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    static string? Str(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    static int? Int(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;

    static DateTime? Date(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v && v.TryGetDateTime(out var d)
        ? d.ToUniversalTime() : null;

    public void Dispose() => _k8s.Dispose();
}
