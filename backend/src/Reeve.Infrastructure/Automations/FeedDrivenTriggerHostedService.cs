using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Automations;

public sealed class FeedDrivenTriggerHostedService(
    TriggerSyncRunner runner,
    IPoolClientRoster roster,
    AutomationTriggerReloader reloader) : BackgroundService
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(30);

    internal TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            var wakes = WakeOnConnectionsAsync(stoppingToken);
            await runner.RunSyncLoopAsync(TriggerLoop.EveryReplica, SyncInterval, stoppingToken);
            await wakes;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await runner.StopFeedDrivenTriggersAsync();
    }

    private async Task WakeOnConnectionsAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await roster.NextConnectionAsync(stoppingToken);
                reloader.RequestSyncHere();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
