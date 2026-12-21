using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.BackendCluster;

public sealed class BackendSiloHealthCheck(IBackendCluster cluster) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            _ = cluster.Grains;
            return Task.FromResult(HealthCheckResult.Healthy("The silo of this replica is active in the backend cluster."));
        }
        catch (WorkflowHostStartingException exception)
        {
            return Task.FromResult(HealthCheckResult.Degraded(exception.Message));
        }
    }
}
