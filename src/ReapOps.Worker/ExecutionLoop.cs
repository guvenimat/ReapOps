using Npgsql;
using ReapOps.Application.Capacity;

namespace ReapOps.Worker;

public sealed class ExecutionLoop(ExecuteApprovedProposals execute, ExecutionOptions options, ILogger<ExecutionLoop> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await execute.RunAsync(ct);
                if (r.Created + r.Changed > 0) log.LogInformation("Executions: {Created} overrides created, {Changed} status changes", r.Created, r.Changed);
                foreach (var error in r.Errors) log.LogWarning("Execution error: {Error}", error);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or HttpRequestException)
            {
                log.LogWarning("Execution run failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, options.IntervalSeconds)), ct);
        }
    }
}
