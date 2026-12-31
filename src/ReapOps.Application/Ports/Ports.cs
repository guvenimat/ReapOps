using ReapOps.Domain.Incidents;

namespace ReapOps.Application.Ports;

public interface IClock
{
    DateTime UtcNow { get; }
}

public interface IMetricsReader
{
    Task<double?> ScalarAsync(string query, DateTime? at, CancellationToken ct);
    Task<IReadOnlyList<string>> MetricNamesAsync(CancellationToken ct);
    Task<IReadOnlyList<Sample>> VectorAsync(string query, DateTime? at, CancellationToken ct);
    Task<IReadOnlyList<MetricSeries>> RangeAsync(string query, DateTime start, DateTime end, TimeSpan step, CancellationToken ct);
}

public sealed record MetricPoint(DateTime At, double Value);

public sealed record MetricSeries(IReadOnlyDictionary<string, string> Labels, IReadOnlyList<MetricPoint> Points);

public interface IClusterReader
{
    Task<WorkloadSnapshot> SnapshotAsync(string @namespace, CancellationToken ct);
}

public sealed record Rollout(string Workload, int Revision, DateTime CreatedAt, IReadOnlyList<string> Images, int Replicas, int ReadyReplicas,
    string? ChangeCause, DateTime? RestartedAt);

public interface IRolloutReader
{
    Task<IReadOnlyList<Rollout>> RolloutsAsync(string @namespace, CancellationToken ct);
}

public sealed record ContainerRun(string Name, int Restarts, string? LastReason, int? LastExitCode);

public interface IPodLogReader
{
    Task<IReadOnlyList<ContainerRun>> ContainersAsync(string @namespace, string pod, CancellationToken ct);
    Task<string> LogAsync(string @namespace, string pod, string container, bool previous, int lines, CancellationToken ct);
}

public interface IIncidentReader
{
    Task<IReadOnlyList<Incident>> ActiveAsync(CancellationToken ct);
    Task<Incident?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<IncidentSummary>> ListAsync(IncidentStatus? status, int limit, CancellationToken ct);
    Task<IReadOnlyList<TimelineEntry>> TimelineAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<MaintenanceWindow>> MaintenanceWindowsAsync(DateTime at, CancellationToken ct);
    Task<int> NotificationsSinceAsync(DateTime since, CancellationToken ct);
}

public interface IIncidentStore
{
    Task SaveAsync(Incident incident, CancellationToken ct);
    Task RecordNotificationAsync(Guid incidentId, string kind, NotifyDecision decision, DateTime at, CancellationToken ct);
}

public interface INotifier
{
    Task NotifyAsync(Notification notification, CancellationToken ct);
}

public sealed record Notification(Guid IncidentId, string Kind, Severity Severity, string Service, string Subject, string Body);

public sealed record IncidentSummary(Guid Id, string Fingerprint, string Service, string Title, Severity Severity, IncidentStatus Status,
    DateTime OpenedAt, DateTime LastSeenAt, DateTime? ResolvedAt);

public sealed record TimelineEntry(string Kind, string Detail, DateTime At);
