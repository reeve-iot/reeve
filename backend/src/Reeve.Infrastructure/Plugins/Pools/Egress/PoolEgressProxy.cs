using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed partial class PoolEgressProxy : IHostedService, IAsyncDisposable
{
    private const string ListenKeys =
        PluginPoolsOptions.SectionName + ":EgressProxy:ListenAddress, "
        + PluginPoolsOptions.SectionName + ":EgressProxy:Port";

    private readonly Socks5Server loopback;
    private readonly Socks5Server? network;
    private readonly PoolEgressProxyOptions? section;
    private readonly ILogger logger;

    public PoolEgressProxy(
        PoolEgressGrants grants,
        SsrfGuard guard,
        IOptions<SsrfGuardOptions> guardOptions,
        IOptions<PluginPoolsOptions> poolsOptions,
        ISafeModeState safeMode,
        TimeProvider timeProvider,
        ILogger<PoolEgressProxy> logger)
    {
        this.logger = logger;
        var connectTimeout = guardOptions.Value.ConnectTimeout;
        loopback = NewServer(grants, guard, connectTimeout, timeProvider, PoolEgressListener.Loopback, IPAddress.Loopback, 0);
        section = poolsOptions.Value.EgressProxy;
        if (section is { IsSet: true } && !safeMode.IsActive)
        {
            network = NewServer(
                grants, guard, connectTimeout, timeProvider, PoolEgressListener.Network,
                IPAddress.Parse(section.ListenAddress!), section.Port!.Value);
        }
        else
        {
            section = null;
        }
    }

    public IPEndPoint EndPoint => loopback.EndPoint;

    public (string Host, int Port)? AdvertisedEndPoint
    {
        get
        {
            _ = loopback.EndPoint;
            return network is null ? null : (section!.AdvertisedHost!, network.EndPoint.Port);
        }
    }

    public int OpenConnections => loopback.OpenConnections + (network?.OpenConnections ?? 0);

    internal Task WhenIdleAsync() =>
        network is null ? loopback.WhenIdleAsync() : Task.WhenAll(loopback.WhenIdleAsync(), network.WhenIdleAsync());

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await loopback.StartAsync();
        if (network is null)
        {
            return;
        }

        try
        {
            await network.StartAsync();
        }
        catch (SocketException exception)
        {
            await loopback.StopAsync(CancellationToken.None);
            throw new InvalidOperationException(
                $"The egress proxy could not listen on {section!.ListenAddress}:{section.Port} for pools that connect from outside "
                + $"({ListenKeys}): {exception.SocketErrorCode}. "
                + "Set the two keys to an address of this host and a port that is free.",
                exception);
        }

        LogListening(logger, network.EndPoint, section!.AdvertisedHost!, network.EndPoint.Port);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var stops = new List<Task> { loopback.StopAsync(cancellationToken) };
        if (network is not null)
        {
            stops.Add(network.StopAsync(cancellationToken));
        }

        await Task.WhenAll(stops);
    }

    public async ValueTask DisposeAsync()
    {
        await loopback.DisposeAsync();
        if (network is not null)
        {
            await network.DisposeAsync();
        }
    }

    private Socks5Server NewServer(
        PoolEgressGrants grants,
        SsrfGuard guard,
        TimeSpan connectTimeout,
        TimeProvider timeProvider,
        PoolEgressListener kind,
        IPAddress address,
        int port) =>
        new(
            new PoolEgressAuthority(grants, kind, guard, connectTimeout, timeProvider, logger),
            address,
            port,
            PoolEgressLimits.HandshakeTimeout,
            PoolEgressLimits.MaxPendingHandshakes,
            timeProvider,
            logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The egress proxy listens on {EndPoint} for pools that connect from outside; they are told to dial {Host}:{Port}.")]
    private static partial void LogListening(ILogger logger, IPEndPoint endPoint, string host, int port);
}
