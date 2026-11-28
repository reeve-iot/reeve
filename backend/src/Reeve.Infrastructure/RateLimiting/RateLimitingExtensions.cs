using System.Threading.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.RateLimiting;

public static class RateLimitingExtensions
{
    public static IServiceCollection AddDistributedRateLimitStorage(this IServiceCollection services)
    {
        services.AddSingleton<IRateLimitStorage, RedisRateLimitStorage>();
        return services;
    }

    public static RateLimitPartition<string> GetDistributedFixedWindowPartition(
        IRateLimitStorage storage,
        RateLimitingStorageOptions options,
        ISystemClock clock,
        TimeProvider timeProvider,
        string policyName,
        string partitionKey,
        int permitLimit,
        TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);

        var counterKey = $"{options.KeyPrefix}:{policyName}:{partitionKey}";

        return RateLimitPartition.Get(
            counterKey,
            _ => new DistributedFixedWindowRateLimiter(storage, counterKey, permitLimit, window, clock, timeProvider));
    }
}
