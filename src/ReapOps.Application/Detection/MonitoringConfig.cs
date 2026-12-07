using System.Globalization;

namespace ReapOps.Application.Detection;

public sealed class MonitoringOptions
{
    public string ConsoleUrl { get; set; } = "http://localhost:8090";
    public int IntervalSeconds { get; set; } = 30;
    public List<MonitoredService> Services { get; set; } = [];
    public ClusterMonitoring Cluster { get; set; } = new();
    public TopologyOptions Topology { get; set; } = new();
}

public sealed class TopologyOptions
{
    public List<TopologyComponent> Components { get; set; } = [];
    public List<TopologyDependency> Dependencies { get; set; } = [];
    public List<string> Hide { get; set; } = [];
}

public sealed class TopologyComponent
{
    public string Name { get; set; } = "";
    public string Workload { get; set; } = "";
    public string? Namespace { get; set; }
    public string? Role { get; set; }
}

public sealed class TopologyDependency
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Kind { get; set; } = "http";
}

public sealed class ClusterMonitoring
{
    public bool NodeConditions { get; set; } = true;
    public List<ThresholdDefinition> Thresholds { get; set; } = [];
}

public sealed class ThresholdDefinition
{
    public string Name { get; set; } = "";
    public string Query { get; set; } = "";
    public double? Warn { get; set; }
    public double? Critical { get; set; }
    public string Direction { get; set; } = "above";
    public string For { get; set; } = "0s";
    public string LabelKey { get; set; } = "instance";
    public string? Unit { get; set; }

    public Domain.Incidents.ThresholdRule Rule() => new(Name, Query, Warn, Critical,
        Direction.Equals("below", StringComparison.OrdinalIgnoreCase) ? Domain.Incidents.ThresholdDirection.Below : Domain.Incidents.ThresholdDirection.Above,
        PromWindow.Parse(For), LabelKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), Unit);
}

public sealed class MonitoredService
{
    public string Name { get; set; } = "";
    public string? Namespace { get; set; }
    public string? Workload { get; set; }
    public List<SloDefinition> Slos { get; set; } = [];
    public List<AnomalyDefinition> Anomalies { get; set; } = [];
    public List<ThresholdDefinition> Thresholds { get; set; } = [];
}

public sealed class AnomalyDefinition
{
    public string Name { get; set; } = "";
    public string Query { get; set; } = "";
    public string Direction { get; set; } = "both";
    public double? Threshold { get; set; }
    public double? MinRelativeChange { get; set; }
    public int? MinHistory { get; set; }
    public int SeasonDays { get; set; } = 7;
}

public sealed class SloDefinition
{
    public string Name { get; set; } = "";
    public double Objective { get; set; }
    public string ErrorRatioQuery { get; set; } = "";
}

public static class PromWindow
{
    public static string Format(TimeSpan window) =>
        window.TotalDays >= 1 && window.TotalDays % 1 == 0 ? $"{(int)window.TotalDays}d"
        : window.TotalHours >= 1 && window.TotalHours % 1 == 0 ? $"{(int)window.TotalHours}h"
        : $"{(int)window.TotalMinutes}m";

    public static string Render(string template, TimeSpan window) =>
        template.Replace("{window}", Format(window), StringComparison.Ordinal);

    public static TimeSpan Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return TimeSpan.Zero;
        var t = text.Trim();
        if (TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var span) && t.Contains(':')) return span;
        if (t.Length < 2 || !double.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0)
            throw new FormatException($"'{text}' is not a duration such as 30s, 15m or 2h");
        return t[^1] switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => throw new FormatException($"'{text}' is not a duration such as 30s, 15m or 2h"),
        };
    }

    public static string Percent(double ratio) => (ratio * 100).ToString("0.###", CultureInfo.InvariantCulture) + "%";
}
