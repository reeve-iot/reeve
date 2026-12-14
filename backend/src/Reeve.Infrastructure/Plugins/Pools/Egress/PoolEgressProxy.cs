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

    private readonly Socks5Server? network;
    private readonly PoolEgressProxyOptions? section;
    private readonly IPEndPoint? networkListen;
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
        if (poolsOptions.Value.EgressProxy is { IsSet: true } configured && !safeMode.IsActive)
        {
            section = configured;
            networkListen = new IPEndPoint(IPAddress.Parse(configured.ListenAddress!), configured.Port!.Value);
            network = new Socks5Server(
                new PoolEgressAuthority(grants, guard, guardOptions.Value.ConnectTimeout, timeProvider, logger),
                networkListen.Address,
                networkListen.Port,
                PoolEgressLimits.HandshakeTimeout,
                PoolEgressLimits.MaxPendingHandshakes,
                PoolEgressLimits.PendingPerSource,
                timeProvider,
                logger);
        }
    }

    public IPEndPoint? EndPoint => network?.EndPoint;

    public (string Host, int Port)? AdvertisedEndPoint =>
        network is null ? null : (section!.AdvertisedHost!.Trim('[', ']'), network.EndPoint.Port);

    public int OpenConnections => network?.OpenConnections ?? 0;

    internal Task WhenIdleAsync() => network?.WhenIdleAsync() ?? Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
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
            throw new InvalidOperationException(
                $"The egress proxy could not listen on {networkListen} for pools that connect from outside "
                + $"({ListenKeys}): {exception.SocketErrorCode}. "
                + "Set the two keys to an address of this host and a port that is free.",
                exception);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var dialHost = DialHost(AdvertisedEndPoint!.Value.Host);
            LogListening(logger, network.EndPoint, dialHost, network.EndPoint.Port);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => network?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => network?.DisposeAsync() ?? ValueTask.CompletedTask;

    private static string DialHost(string host) => host.Contains(':') ? $"[{host}]" : host;

    [LoggerMessage(Level = LogLevel.Information, Message = "The egress proxy listens on {EndPoint} for pools that connect from outside; they are told to dial {Host}:{Port}.")]
    private static partial void LogListening(ILogger logger, IPEndPoint endPoint, string host, int port);
}
