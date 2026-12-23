using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Blueprints;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Widgets;

namespace Reeve.Infrastructure.Repositories.Sync;

internal sealed class RepositorySyncWork(IServiceProvider services, ILogger<RepositorySyncWork> logger)
{
    public async Task<RepositorySyncResult> RunAsync(
        RepositorySyncTarget target, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken stop)
    {
        try
        {
            await SyncAsync(target, actorUserId, trigger, stop);
            return new RepositorySyncResult.Synced();
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return new RepositorySyncResult.NotFound();
        }
        catch (PluginInstallFailedException ex)
        {
            return new RepositorySyncResult.Refused(ex.Reason, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Syncing the {Kind} repository {RepositoryId} failed.", target.Kind, target.RepositoryId);
            return DatabaseContention.IsDatabaseFault(ex)
                ? new RepositorySyncResult.Refused(RepositorySyncFailure.DatabaseFaultCode, RepositorySyncFailure.DatabaseFaultMessage)
                : new RepositorySyncResult.Failed(RepositorySyncFailure.Describe(ex, stop));
        }
    }

    private Task SyncAsync(RepositorySyncTarget target, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken stop) =>
        target.Kind switch
        {
            RepositorySyncKind.Plugin => services.GetRequiredService<PluginRepositoryService>()
                .SyncInternalAsync(target.RepositoryId, actorUserId, stop),
            RepositorySyncKind.Blueprint => services.GetRequiredService<BlueprintRepositoryService>()
                .SyncRepositoryInternalAsync(target.RepositoryId, fetchWhenRevisionUnknown: trigger == RepositorySyncTrigger.Requested, stop),
            RepositorySyncKind.Widget => services.GetRequiredService<WidgetRepositoryService>()
                .SyncRepositoryInternalAsync(target.RepositoryId, stop),
            RepositorySyncKind.Index => services.GetRequiredService<ResourceIndexSyncService>()
                .SyncAsync(target.RepositoryId, stop),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target.Kind, null),
        };

    private static bool IsNotFound(Exception failure) =>
        failure is BlueprintRepositoryNotFoundException
            or WidgetRepositoryNotFoundException
            or ResourceIndexNotFoundException
            or PluginInstallFailedException { Reason: PluginRepositoryService.RepositoryNotFoundCode };
}
