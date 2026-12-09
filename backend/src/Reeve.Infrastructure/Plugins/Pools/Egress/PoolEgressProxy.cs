using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolEgressProxy(
    PoolEgressGrants grants,
    SsrfGuard guard,
    IOptions<SsrfGuardOptions> guardOptions,
    TimeProvider timeProvider,
    ILogger<PoolEgressProxy> logger) : IHostedService, IAsyncDisposable
{
    private readonly Socks5Server server = new(
        new PoolEgressAuthority(grants, guard, guardOptions.Value.ConnectTimeout, timeProvider, logger),
        PoolEgressLimits.HandshakeTimeout,
        PoolEgressLimits.MaxPendingHandshakes,
        timeProvider,
        logger);

    public IPEndPoint EndPoint => server.EndPoint;

    public (string Host, int Port)? AdvertisedEndPoint
    {
        get
        {
            _ = server.EndPoint;
            return null;
        }
    }

    public int OpenConnections => server.OpenConnections;

    internal Task WhenIdleAsync() => server.WhenIdleAsync();

    public Task StartAsync(CancellationToken cancellationToken) => server.StartAsync();

    public Task StopAsync(CancellationToken cancellationToken) => server.StopAsync(cancellationToken);

    public ValueTask DisposeAsync() => server.DisposeAsync();
}
