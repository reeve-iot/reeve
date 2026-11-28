namespace Reeve.Infrastructure.RateLimiting;

public interface IRateLimitStorage
{
    Task<RateLimitAcquisitionResult> TryAcquireAsync(
        string key,
        int permitLimit,
        TimeSpan window,
        CancellationToken cancellationToken = default);

    Task ReleaseAsync(string key, CancellationToken cancellationToken = default);
}

public readonly record struct RateLimitAcquisitionResult(bool Allowed, long Count, TimeSpan RetryAfter);
