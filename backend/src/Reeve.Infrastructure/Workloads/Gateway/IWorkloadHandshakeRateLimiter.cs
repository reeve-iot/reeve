namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadHandshakeRateLimiter
{
    Task<bool> TryAcquireAsync(string? source, CancellationToken cancellationToken = default);

    Task ReleaseAsync(string? source, CancellationToken cancellationToken = default);
}
