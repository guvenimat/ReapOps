using Npgsql;
using ReapOps.Application.Capacity;

namespace ReapOps.Worker;

public sealed class VerificationLoop(VerifyExecutions verify, VerificationOptions options, ILogger<VerificationLoop> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await verify.RunAsync(ct);
                if (r.Started + r.Decided > 0) log.LogInformation("Verifications: {Started} started, {Decided} decided", r.Started, r.Decided);
                foreach (var error in r.Errors) log.LogWarning("Verification error: {Error}", error);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or HttpRequestException)
            {
                log.LogWarning("Verification run failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, options.IntervalSeconds)), ct);
        }
    }
}
