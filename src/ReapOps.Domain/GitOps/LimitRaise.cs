using System.Text.RegularExpressions;
using ReapOps.Domain.Nodes;

namespace ReapOps.Domain.GitOps;

public sealed record WorkloadLimits(string? Cpu, string? Memory, bool RolledOut);

public sealed record LimitTarget(string ValuesPath, string? MaxCpu, string? MaxMemory);

public sealed partial record LimitRaise(string Key, string ValuesPath, string? Cpu, string? Memory)
{
    public const string Keep = "keep";

    [GeneratedRegex(@"\A([1-9][0-9]{0,5}m|[1-9][0-9]{0,2})\z")]
    private static partial Regex CpuFormat();

    [GeneratedRegex(@"\A[1-9][0-9]{0,5}(Mi|Gi)\z")]
    private static partial Regex MemoryFormat();

    public string Namespace => Key.Split('/')[0];

    public string Workload => Key.Split('/')[1];

    public IReadOnlyList<KeyValuePair<string, string>> Values
    {
        get
        {
            var values = new List<KeyValuePair<string, string>>();
            if (Cpu is not null) values.Add(new("cpu", Cpu));
            if (Memory is not null) values.Add(new("memory", Memory));
            return values;
        }
    }

    public string Describe() => string.Join(", ", Values.Select(v => $"{v.Key} limit {v.Value}"));

    public static (LimitRaise? Raise, string? Error) Resolve(IReadOnlyDictionary<string, string> parameters,
        IReadOnlyDictionary<string, LimitTarget> targets, IReadOnlyCollection<string> namespaces)
    {
        var workload = parameters.GetValueOrDefault("workload")?.Trim() ?? "";
        if (workload.Length == 0) return (null, "workload is required");
        var matches = targets.Keys
            .Where(k => k.Split('/') is [var ns, var name] && namespaces.Contains(ns) && (name == workload || k == workload)).ToList();
        if (matches.Count == 0)
            return (null, $"workload '{workload}' has no configured limit target in the watched namespaces ({string.Join(", ", namespaces)})");
        if (matches.Count > 1)
            return (null, $"workload '{workload}' matches more than one target ({string.Join(", ", matches)}); use <namespace>/<name>");
        var target = targets[matches[0]];
        var cpu = Value(parameters, "cpu");
        var memory = Value(parameters, "memory");
        if (cpu is null && memory is null) return (null, $"give a new cpu or memory limit; '{Keep}' leaves one unchanged");
        if (cpu is not null && !CpuFormat().IsMatch(cpu)) return (null, $"cpu must look like 500m or 2, or be '{Keep}'");
        if (memory is not null && !MemoryFormat().IsMatch(memory)) return (null, $"memory must look like 512Mi or 1Gi, or be '{Keep}'");
        if (cpu is not null && Quantity.CpuMillis(cpu) > Quantity.CpuMillis(target.MaxCpu))
            return (null, $"cpu {cpu} is above the maximum {target.MaxCpu ?? "0"} for {matches[0]}");
        if (memory is not null && Quantity.Bytes(memory) > Quantity.Bytes(target.MaxMemory))
            return (null, $"memory {memory} is above the maximum {target.MaxMemory ?? "0"} for {matches[0]}");
        return (new LimitRaise(matches[0], target.ValuesPath, cpu, memory), null);
    }

    public string? NotARaise(WorkloadLimits current) =>
        (Cpu is null ? null : Check("cpu", Cpu, current.Cpu, Quantity.CpuMillis))
        ?? (Memory is null ? null : Check("memory", Memory, current.Memory, Quantity.Bytes));

    public bool IsLive(WorkloadLimits current) => current.RolledOut
        && (Cpu is null || Quantity.CpuMillis(current.Cpu) == Quantity.CpuMillis(Cpu))
        && (Memory is null || Quantity.Bytes(current.Memory) == Quantity.Bytes(Memory));

    static string? Check(string name, string wanted, string? current, Func<string?, long> parse) => current is null
        ? $"the workload has no {name} limit now, so a limit would lower it"
        : parse(wanted) <= parse(current) ? $"{name} {wanted} does not raise the current limit {current}" : null;

    static string? Value(IReadOnlyDictionary<string, string> parameters, string key) =>
        parameters.GetValueOrDefault(key)?.Trim() is { Length: > 0 } v && !v.Equals(Keep, StringComparison.OrdinalIgnoreCase) ? v : null;
}
