using ReapOps.Application.Capacity;

namespace ReapOps.Controller;

public sealed class ReconcileLoop(ReconcileOverrides reconcile, CapacityOptions options, ILogger<ReconcileLoop> log) : BackgroundService
{
    public static readonly string HeartbeatFile = Path.Combine(Path.GetTempPath(), "reapops-controller.alive");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        log.LogInformation("Reconciling capacity overrides in {Namespaces} every {Seconds} s with hard caps for {Caps}",
            string.Join(", ", options.Namespaces), options.IntervalSeconds, string.Join(", ", options.HardCaps.Select(c => $"{c.Key}={c.Value}")));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await reconcile.RunAsync(ct);
                if (r.Applied + r.Restored + r.Rejected + r.Held + r.Failed > 0)
                    log.LogInformation("Reconciled {Overrides} overrides: {Applied} applied, {Restored} restored, {Rejected} rejected, {Held} held, {Failed} failed",
                        r.Overrides, r.Applied, r.Restored, r.Rejected, r.Held, r.Failed);
                foreach (var error in r.Errors) log.LogWarning("Reconcile error: {Error}", error);
                await File.WriteAllTextAsync(HeartbeatFile, DateTime.UtcNow.ToString("O"), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Reconcile run failed with {Type}: {Message}", ex.GetType().Name, ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, options.IntervalSeconds)), ct);
        }
    }
}
