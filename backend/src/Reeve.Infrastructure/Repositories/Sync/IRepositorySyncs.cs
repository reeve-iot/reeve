using Microsoft.Extensions.Logging;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Repositories.Sync;

public interface IRepositorySyncs
{
    Task<RepositorySyncResult> SyncAsync(
        RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken);

    Task StartDueAsync();
}

internal sealed partial class RepositorySyncs(IBackendCluster cluster, ILogger<RepositorySyncs> logger) : IRepositorySyncs
{
    public async Task<RepositorySyncResult> SyncAsync(
        RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sync = cluster.Grains
            .GetGrain<IRepositorySyncGrain>(new RepositorySyncTarget(kind, repositoryId).ToKey())
            .SyncAsync(actorUserId, trigger);
        if (trigger == RepositorySyncTrigger.Requested)
        {
            _ = StartDueAfterAsync(sync);
        }

        return await sync.WaitAsync(cancellationToken);
    }

    private async Task StartDueAfterAsync(Task sync)
    {
        await sync.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await StartDueAsync();
    }

    public async Task StartDueAsync()
    {
        try
        {
            await cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync(CatalogueStep.Name);
        }
        catch (WorkflowHostStartingException)
        {
        }
        catch (Exception exception)
        {
            LogNotStarted(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The catalogue could not be asked to sync what is due. A new repository is synced with the next one that is due; sync it by hand to have it at once.")]
    private static partial void LogNotStarted(ILogger logger, Exception exception);
}
