using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed partial class PoolClientSupervisor(
    PoolClients clients,
    IReplicaPhase phase,
    IClusterGenerations generations,
    ISafeModeState safeMode,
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
                var seen = phase.Current;
                await ApplyAsync(seen, stoppingToken).ConfigureAwait(false);
                await WaitAsync(seen, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await clients.ApplyAsync(new Dictionary<string, string>(), CancellationToken.None).ConfigureAwait(false);
    }

    private IReadOnlyDictionary<string, string> CurrentTokenHashes() =>
        generations.Current?.Get<PluginPoolState>(PluginPoolState.AggregateType)?.TokenHashes ?? new Dictionary<string, string>();

    private async Task ApplyAsync(ReplicaPhase seen, CancellationToken stoppingToken)
    {
        try
        {
            await clients.ApplyAsync(PoolClientDemand.Of(seen, safeMode.IsActive, CurrentTokenHashes()), stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogApplyFailed(logger, exception.Message);
        }
    }

    private async Task WaitAsync(ReplicaPhase seen, CancellationToken stoppingToken)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task[] waits =
        [
            Task.Delay(Recheck, clock, round.Token),
            offered.Reader.WaitToReadAsync(round.Token).AsTask(),
            phase.WaitForChangeAsync(seen, round.Token),
        ];
        try
        {
            await Task.WhenAny(waits).ConfigureAwait(false);
        }
        finally
        {
            await round.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(waits.Select(Observe)).ConfigureAwait(false);
        }
    }

    private static async Task Observe(Task wait)
    {
        try
        {
            await wait.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool clients could not be brought in line with the pools and are tried again: {Reason}")]
    private static partial void LogApplyFailed(ILogger logger, string reason);
}
