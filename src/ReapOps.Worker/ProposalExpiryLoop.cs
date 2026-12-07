using Npgsql;
using ReapOps.Application.Approvals;

namespace ReapOps.Worker;

public sealed class ProposalExpiryLoop(ExpireProposals expire, ILogger<ProposalExpiryLoop> log) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var expired = await expire.RunAsync(ct);
                if (expired > 0) log.LogInformation("Expired {Count} proposals", expired);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                log.LogWarning("Proposal expiry run failed: {Message}", ex.Message);
            }
            await Task.Delay(Interval, ct);
        }
    }
}
