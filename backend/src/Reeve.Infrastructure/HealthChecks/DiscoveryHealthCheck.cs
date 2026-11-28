using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;

namespace Reeve.Infrastructure.HealthChecks;

public sealed class DiscoveryHealthCheck(
    DiscoveryService discoveryService,
    IOptions<DiscoveryOptions> options) : IHealthCheck
{
    private readonly DiscoveryOptions options = options.Value;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var lastScan = discoveryService.LastSuccessfulScanUtc;

        if (lastScan == null)
        {
            var threshold = TimeSpan.FromSeconds(options.IntervalSeconds * 2);
            return Task.FromResult(HealthCheckResult.Degraded(
                $"No discovery scan has completed yet. Expected within {threshold.TotalSeconds}s of startup."));
        }

        var elapsed = DateTimeOffset.UtcNow - lastScan.Value;
        var degradedThreshold = TimeSpan.FromSeconds(options.IntervalSeconds * 2);

        if (elapsed > degradedThreshold)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"Last discovery scan was {elapsed.TotalSeconds:F0}s ago (threshold: {degradedThreshold.TotalSeconds}s)."));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            $"Last discovery scan completed {elapsed.TotalSeconds:F0}s ago."));
    }
}
