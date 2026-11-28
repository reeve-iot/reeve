using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Automations;

public sealed class FeedDrivenTriggerHostedService(TriggerSyncRunner runner) : BackgroundService
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(30);

    internal TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            await runner.RunSyncLoopAsync(includeLeaderOwned: false, SyncInterval, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await runner.StopFeedDrivenTriggersAsync();
    }
}
