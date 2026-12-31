using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReapOps.Application.Ports;
using ReapOps.Domain.Incidents;

namespace ReapOps.Infrastructure.Signals;

public sealed class PrometheusReader : IMetricsReader, IDisposable
{
    readonly HttpClient _http;

    public PrometheusReader(IConfiguration cfg)
    {
        var url = cfg["Prometheus:Url"] ?? throw new InvalidOperationException("Prometheus:Url is not set");
        _http = new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct)
    {
        var url = "api/v1/query?query=" + Uri.EscapeDataString(query);
        if (at is { } t) url += "&time=" + new DateTimeOffset(t, TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var res = await _http.GetAsync(url, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Prometheus returned {(int)res.StatusCode}: {Truncate(body)}");
        return Parse(body);
    }

    public static double? Parse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        var result = data.GetProperty("result");
        JsonElement value;
        switch (data.GetProperty("resultType").GetString())
        {
            case "scalar":
                value = result;
                break;
            case "vector" when result.GetArrayLength() > 0:
                value = result[0].GetProperty("value");
                break;
            default:
                return null;
        }
        var text = value[1].GetString();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    public async Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct)
    {
        using var res = await _http.GetAsync("api/v1/label/__name__/values", ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Prometheus returned {(int)res.StatusCode}: {Truncate(body)}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    public async Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct) =>
        ParseVector(await GetAsync("api/v1/query?query=" + Uri.EscapeDataString(query) + (at is { } t ? "&time=" + Unix(t) : ""), ct));

    public async Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct) =>
        ParseMatrix(await GetAsync("api/v1/query_range?query=" + Uri.EscapeDataString(query)
            + "&start=" + Unix(start) + "&end=" + Unix(end) + "&step=" + ((long)Math.Max(1, step.TotalSeconds)).ToString(CultureInfo.InvariantCulture), ct));

    static string Unix(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var res = await _http.GetAsync(url, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Prometheus returned {(int)res.StatusCode}: {Truncate(body)}");
        return body;
    }

    public static IReadOnlyList<Sample> ParseVector(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        var result = data.GetProperty("result");
        if (data.GetProperty("resultType").GetString() == "scalar")
            return Number(result[1]) is { } scalar ? [new Sample(new Dictionary<string, string>(), scalar)] : [];
        var list = new List<Sample>();
        foreach (var item in result.EnumerateArray())
            if (Number(item.GetProperty("value")[1]) is { } v) list.Add(new Sample(Labels(item), v));
        return list;
    }

    public static IReadOnlyList<MetricSeries> ParseMatrix(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var list = new List<MetricSeries>();
        foreach (var item in doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray())
        {
            var points = new List<MetricPoint>();
            foreach (var pair in item.GetProperty("values").EnumerateArray())
                if (Number(pair[1]) is { } v)
                    points.Add(new MetricPoint(DateTimeOffset.FromUnixTimeMilliseconds((long)(pair[0].GetDouble() * 1000)).UtcDateTime, v));
            list.Add(new MetricSeries(Labels(item), points));
        }
        return list;
    }

    static Dictionary<string, string> Labels(JsonElement item) => item.TryGetProperty("metric", out var m)
        ? m.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal) : [];

    static double? Number(JsonElement e) =>
        double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    static string Truncate(string s) => s.Length > 300 ? s[..300] : s;

    public void Dispose() => _http.Dispose();
}
