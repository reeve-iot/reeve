using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Repositories;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Infrastructure.Repositories;

public sealed class ResourceIndexOptions
{
    public const string SectionName = "Repositories";

    public int IndexSyncIntervalHours { get; set; } = 6;
}

internal sealed class ResourceIndexSyncJob(
    IServiceScopeFactory scopeFactory,
    IOptions<ResourceIndexOptions> options,
    ISafeModeState safeModeState,
    IFeatureConfig<IndexesConfig> indexesConfig,
    ManagedIndexesSignal indexesChanged,
    IConfigActionRunner runner,
    TimeProvider time,
    ILogger<ResourceIndexSyncJob> logger) : IOwnedJob
{
    public const string Key = "resource-index-sync";

    internal static readonly TimeSpan FirstRunDelay = TimeSpan.FromSeconds(25);

    private readonly TimeSpan interval = TimeSpan.FromHours(options.Value.IndexSyncIntervalHours > 0 ? options.Value.IndexSyncIntervalHours : 6);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        if (safeModeState.IsActive)
        {
            logger.LogInformation("Safe mode is active. The resource index sync job is idle.");
            return;
        }

        try
        {
            await Task.Delay(FirstRunDelay, time, stop).ConfigureAwait(false);

            while (!stop.IsCancellationRequested)
            {
                var changed = indexesChanged.Next;
                try { await SyncAllAsync(context, stop).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OwnershipLostException && !stop.IsCancellationRequested)
                {
                    logger.LogError(ex, "Resource index sync pass error.");
                }

                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var delay = Task.Delay(interval, time, wait.Token);
                await Task.WhenAny(delay, changed).ConfigureAwait(false);
                await wait.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task SyncAllAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        if (indexesConfig.IsManaged)
        {
            context.EnsureOwner();
            using var rowsScope = scopeFactory.CreateScope();
            var creator = await rowsScope.ServiceProvider.GetRequiredService<IPluginSystemUserResolver>().GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
            await rowsScope.ServiceProvider.GetRequiredService<ManagedIndexRows>().EnsureAsync(creator, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<Guid> indexIds = [];
        await runner.TryRunAsync(_ =>
        {
            if (indexesConfig.TryGet() is { } config)
                indexIds = config.EnabledByPriority().Select(i => i.Id).ToList();
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);

        foreach (var id in indexIds)
        {
            try
            {
                context.EnsureOwner();
                using var indexScope = scopeFactory.CreateScope();
                var result = await indexScope.ServiceProvider.GetRequiredService<IRepositorySyncs>()
                    .SyncAsync(RepositorySyncKind.Index, id, actorUserId: null, RepositorySyncTrigger.Scheduled, cancellationToken).ConfigureAwait(false);
                result.ThrowIfNotSynced(() => new ResourceIndexNotFoundException(id));
            }
            catch (Exception ex) when (ex is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed to sync resource index {IndexId}.", id);
            }
        }
    }
}
