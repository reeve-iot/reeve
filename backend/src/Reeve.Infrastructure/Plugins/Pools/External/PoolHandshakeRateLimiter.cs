using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public sealed class PoolHandshakeRateLimiter(IWorkloadClock clock, IOptions<WorkloadGatewayOptions> options, ILoggerFactory loggerFactory)
{
    private readonly WorkloadHandshakeRateLimiter limiter = new(clock, options, loggerFactory.CreateLogger<WorkloadHandshakeRateLimiter>());

    public Task<bool> TryAcquireAsync(string? source, CancellationToken cancellationToken = default) =>
        limiter.TryAcquireAsync(source, cancellationToken);

    public Task<HandshakeVerdict> AcquireAsync(string? source, CancellationToken cancellationToken = default) =>
        limiter.AcquireAsync(source, cancellationToken);

    public Task ReleaseAsync(string? source, CancellationToken cancellationToken = default) =>
        limiter.ReleaseAsync(source, cancellationToken);
}
