using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Reeve.Infrastructure.HealthChecks;

public sealed class ResilientRedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    internal const int UnhealthyThreshold = 3;

    private int _consecutiveFailures;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var db = redis.GetDatabase();
            await db.PingAsync().ConfigureAwait(false);

            Interlocked.Exchange(ref _consecutiveFailures, 0);
            return HealthCheckResult.Healthy("Redis connection established.");
        }
        catch (Exception ex)
        {
            var failures = Interlocked.Increment(ref _consecutiveFailures);

            if (failures >= UnhealthyThreshold)
            {
                return HealthCheckResult.Unhealthy(
                    $"Redis unavailable for {failures} consecutive checks: {ex.Message}",
                    ex);
            }

            return HealthCheckResult.Degraded(
                $"Redis ping failed (attempt {failures}/{UnhealthyThreshold}): {ex.Message}",
                ex);
        }
    }
}
