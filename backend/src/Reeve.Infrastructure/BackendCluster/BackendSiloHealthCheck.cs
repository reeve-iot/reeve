using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Infrastructure.BackendCluster;

public sealed class BackendSiloHealthCheck(IBackendCluster cluster) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var status = cluster.Status;
        return Task.FromResult(status.State switch
        {
            BackendSiloState.Up => HealthCheckResult.Healthy("The silo of this replica is active in the backend cluster."),
            BackendSiloState.Starting => HealthCheckResult.Degraded("The silo of this replica is starting in the backend cluster."),
            BackendSiloState.Restarting => HealthCheckResult.Degraded(
                $"The silo of this replica is restarting in the backend cluster: {status.Detail}"),
            BackendSiloState.SafeMode => HealthCheckResult.Degraded(
                "This replica runs in safe mode and has no silo in the backend cluster."),
            _ => throw new InvalidOperationException("The silo state is not a known case."),
        });
    }
}
