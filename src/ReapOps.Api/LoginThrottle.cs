using System.Threading.RateLimiting;

namespace ReapOps.Api;

public sealed class LoginThrottle : IDisposable
{
    public const int AttemptsPerName = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    public const int ConcurrentHashes = 4;
    public const int HashQueue = 8;

    readonly PartitionedRateLimiter<string> _perName = PartitionedRateLimiter.Create<string, string>(name =>
        RateLimitPartition.GetFixedWindowLimiter(name, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = AttemptsPerName,
            Window = Window,
            QueueLimit = 0,
            AutoReplenishment = true,
        }));

    readonly ConcurrencyLimiter _hashing = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = ConcurrentHashes,
        QueueLimit = HashQueue,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });

    public static string Key(string? name)
    {
        var key = (name ?? "").Trim().ToLowerInvariant();
        return key.Length > 60 ? key[..60] : key;
    }

    public RateLimitLease AttemptForName(string? name) => _perName.AttemptAcquire(Key(name));

    public ValueTask<RateLimitLease> HashingAsync(CancellationToken ct) => _hashing.AcquireAsync(1, ct);

    public static int RetryAfterSeconds(RateLimitLease lease) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? Math.Max(1, (int)Math.Ceiling(after.TotalSeconds)) : 1;

    public void Dispose()
    {
        _perName.Dispose();
        _hashing.Dispose();
    }
}
