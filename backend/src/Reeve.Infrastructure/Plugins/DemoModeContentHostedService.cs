using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins.DemoContent;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class DemoModeContentHostedService(
    IServiceScopeFactory scopeFactory,
    IBackendCluster cluster,
    IReplicaPhase replicaPhase,
    TimeProvider time,
    IOptions<DemoModeOptions> demoModeOptions,
    ILogger<DemoModeContentHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!demoModeOptions.Value.Enabled)
        {
            return;
        }

        try
        {
            var seen = replicaPhase.Current;
            while (seen != ReplicaPhase.Serving)
            {
                seen = await replicaPhase.WaitForChangeAsync(seen, stoppingToken);
            }

            while (!await TryStartAsync(stoppingToken))
            {
                await Task.Delay(RetryDelay, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> TryStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var grain = cluster.Grains.GetGrain<IDemoContentGrain>(IDemoContentGrain.Home);
            var latest = await grain.GetLatestAsync().WaitAsync(cancellationToken);
            if (latest?.State != DemoContentRunState.Succeeded)
            {
                var run = await grain.StartAsync(await ReadTargetAsync(cancellationToken)).WaitAsync(cancellationToken);
                LogStarted(logger, run.RunId);
            }

            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogNotStarted(logger, exception, RetryDelay);
            return false;
        }
    }

    private async Task<DemoContentTarget> ReadTargetAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var administratorId = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Users
            .Where(user => user.IsBuiltInAdministrator)
            .Select(user => (Guid?)user.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return new DemoContentTarget(
            HomeId: DemoSeed.DemoIds.DemoHomeId,
            OwnerUserId: DemoSeed.DemoIds.DemoUserId,
            WorkflowOwnerUserId: administratorId ?? DemoSeed.DemoIds.DemoUserId,
            ManageFavorites: true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo mode started the demo-content run {RunId}.")]
    private static partial void LogStarted(ILogger logger, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Demo mode could not start its demo-content run; it tries again in {Delay}.")]
    private static partial void LogNotStarted(ILogger logger, Exception exception, TimeSpan delay);
}
