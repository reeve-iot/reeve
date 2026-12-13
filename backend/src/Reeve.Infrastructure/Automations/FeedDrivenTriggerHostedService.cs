using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Automations;

public sealed class FeedDrivenTriggerHostedService(
    TriggerSyncRunner runner,
    IPoolPublications publications,
    AutomationTriggerReloader reloader) : BackgroundService
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(30);

    internal TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            using var observation = publications.Observe(_ =>
            {
                runner.NotePoolPublished();
                reloader.RequestSyncHere();
            });
            await runner.RunSyncLoopAsync(TriggerLoop.EveryReplica, SyncInterval, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await runner.StopFeedDrivenTriggersAsync();
    }
}
