using Reeve.Application.Abstractions;
using Reeve.Infrastructure.RateLimiting;

namespace Reeve.Tests.Shared.Fakes;

public sealed class InMemoryRateLimitStorage(ISystemClock clock) : IRateLimitStorage
{
    private readonly Dictionary<string, (DateTimeOffset EndsAt, long Count)> windows = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    public Task<RateLimitAcquisitionResult> TryAcquireAsync(
        string key,
        int permitLimit,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        var now = clock.UtcNow;
        lock (gate)
        {
            (DateTimeOffset EndsAt, long Count) current = windows.TryGetValue(key, out var existing) && existing.EndsAt > now
                ? (existing.EndsAt, existing.Count + 1)
                : (now + window, 1L);
            windows[key] = current;

            var allowed = current.Count <= permitLimit;
            var retryAfter = allowed ? TimeSpan.Zero : current.EndsAt - now;
            return Task.FromResult(new RateLimitAcquisitionResult(allowed, current.Count, retryAfter));
        }
    }

    public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var now = clock.UtcNow;
        lock (gate)
        {
            if (windows.TryGetValue(key, out var existing) && existing.EndsAt > now && existing.Count > 0)
            {
                windows[key] = existing with { Count = existing.Count - 1 };
            }
        }

        return Task.CompletedTask;
    }
}
