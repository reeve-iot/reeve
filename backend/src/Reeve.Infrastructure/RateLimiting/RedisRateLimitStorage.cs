using StackExchange.Redis;

namespace Reeve.Infrastructure.RateLimiting;

public sealed class RedisRateLimitStorage : IRateLimitStorage
{
    private const int ReleaseAttempts = 5;

    private readonly IConnectionMultiplexer _redis;

    public RedisRateLimitStorage(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    public async Task<RateLimitAcquisitionResult> TryAcquireAsync(
        string key,
        int permitLimit,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        cancellationToken.ThrowIfCancellationRequested();

        var db = _redis.GetDatabase();
        var windowMs = (long)Math.Max(1, window.TotalMilliseconds);

        var transaction = db.CreateTransaction();
        var incremented = transaction.StringIncrementAsync(key);
        _ = transaction.KeyExpireAsync(key, TimeSpan.FromMilliseconds(windowMs), ExpireWhen.HasNoExpiry);
        var timeToLive = transaction.KeyTimeToLiveAsync(key);
        await transaction.ExecuteAsync().ConfigureAwait(false);

        var count = await incremented.ConfigureAwait(false);
        var ttl = await timeToLive.ConfigureAwait(false);

        var allowed = count <= permitLimit;
        var remaining = ttl is { } left && left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(windowMs);
        var retryAfter = allowed ? TimeSpan.Zero : remaining;

        return new RateLimitAcquisitionResult(allowed, count, retryAfter);
    }

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();

        var db = _redis.GetDatabase();
        for (var attempt = 0; attempt < ReleaseAttempts; attempt++)
        {
            var transaction = db.CreateTransaction();
            var exists = transaction.AddCondition(Condition.KeyExists(key));
            var positive = transaction.AddCondition(Condition.StringNotEqual(key, 0));
            _ = transaction.StringDecrementAsync(key);
            if (await transaction.ExecuteAsync().ConfigureAwait(false) || !exists.WasSatisfied || !positive.WasSatisfied)
            {
                return;
            }
        }
    }
}
