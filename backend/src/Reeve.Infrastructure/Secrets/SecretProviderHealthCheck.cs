using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Application.Secrets;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Secrets;

public sealed class SecretProviderHealthCheck(
    ISecretProvider provider,
    SecretProviderHealthSnapshot snapshot,
    TimeProvider timeProvider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var healthy = await provider.CheckHealthAsync(cancellationToken);
            var reason = healthy ? null : provider.HealthFailure ?? "health check failed";
            snapshot.Set(provider.Id, healthy ? SecretProviderHealthStatuses.Healthy : SecretProviderHealthStatuses.Degraded, reason, timeProvider.GetUtcNow());
            return healthy
                ? HealthCheckResult.Healthy($"Secret provider '{provider.Id}' is healthy.")
                : HealthCheckResult.Degraded($"Secret provider '{provider.Id}' is degraded: {reason}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            snapshot.Set(provider.Id, SecretProviderHealthStatuses.Degraded, exception.Message, timeProvider.GetUtcNow());
            return HealthCheckResult.Degraded($"Secret provider '{provider.Id}' is degraded: {exception.Message}");
        }
    }
}
