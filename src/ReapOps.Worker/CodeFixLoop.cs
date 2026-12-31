using Npgsql;
using ReapOps.Application.GitOps;

namespace ReapOps.Worker;

public sealed class CodeFixLoop(CodeFixes fixes, GitOpsOptions options, ILogger<CodeFixLoop> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await fixes.RunAsync(ct);
                if (r.Changed > 0) log.LogInformation("Code fixes: {Changed} status changes", r.Changed);
                foreach (var error in r.Errors) log.LogWarning("Code fix error: {Error}", error);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or HttpRequestException)
            {
                log.LogWarning("Code fix run failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, options.CodeFix.IntervalSeconds)), ct);
        }
    }
}
