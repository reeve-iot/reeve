using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Infrastructure.HealthChecks;

public interface ICoordinationPeerStatus
{
    HealthCheckResult Current { get; }
}

public sealed class CoordinationHealthCheck(ICoordinationPeerStatus status) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(status.Current);
}
