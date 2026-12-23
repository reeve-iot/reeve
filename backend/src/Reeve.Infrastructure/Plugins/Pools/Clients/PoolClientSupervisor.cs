using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed partial class PoolClientSupervisor(
    PoolClients clients,
    PoolClusterStores stores,
    IConfigView<PluginConfig> config,
    TimeProvider clock,
    ILogger<PoolClientSupervisor> logger) : BackgroundService, IPoolClientIntake
{
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(30);

    private readonly Channel<bool> offered = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Offer() => offered.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                offered.Reader.TryRead(out _);
                await ApplyAsync(stoppingToken).ConfigureAwait(false);
                await WaitAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await clients.CloseAsync().ConfigureAwait(false);
    }

    private async Task ApplyAsync(CancellationToken stoppingToken)
    {
        if (config.TryGet()?.Pools.TokenHashes is not { } hashes)
        {
            return;
        }

        try
        {
            var wanted = hashes.ToDictionary(pair => pair.Key, pair => PoolTokenFingerprint.OfHash(pair.Value), StringComparer.Ordinal);
            await clients.ApplyAsync(wanted, stoppingToken).ConfigureAwait(false);
            stores.Retain(hashes.Keys.ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogApplyFailed(logger, exception.Message);
        }
    }

    private async Task WaitAsync(CancellationToken stoppingToken)
    {
        using var recheck = new CancellationTokenSource(Recheck, clock);
        using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, recheck.Token);
        try
        {
            await offered.Reader.WaitToReadAsync(round.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool clients could not be brought in line with the pools and are tried again: {Reason}")]
    private static partial void LogApplyFailed(ILogger logger, string reason);
}
