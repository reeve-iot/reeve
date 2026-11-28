using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Application.Bootstrap;

namespace Reeve.Infrastructure.HealthChecks;

public sealed class SafeModeReadinessCheck(ISafeModeState safeMode) : IHealthCheck
{
    public const string Name = "safe-mode";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(safeMode.IsActive
            ? HealthCheckResult.Unhealthy(
                "This replica runs in safe mode and takes no traffic.",
                data: new Dictionary<string, object> { ["reason"] = safeMode.Reason ?? "unspecified" })
            : HealthCheckResult.Healthy("This replica is not in safe mode."));
}

public static class SafeModeReadinessCheckExtensions
{
    public static IHealthChecksBuilder AddSafeModeReadiness(this IHealthChecksBuilder builder) =>
        builder.AddCheck<SafeModeReadinessCheck>(SafeModeReadinessCheck.Name, tags: ["ready"]);
}
