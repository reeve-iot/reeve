using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Blueprints;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

public sealed partial class BlueprintRepositorySyncRunner(
    IServiceScopeFactory scopeFactory,
    ISafeModeState safeModeState,
    ILogger<BlueprintRepositorySyncRunner> logger)
{
    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            logger.LogInformation("Safe mode is active. Blueprint sync is idle.");
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var syncService = scope.ServiceProvider.GetRequiredService<BlueprintRepositoryService>();

        var repos = await db.BlueprintRepositories
            .AsNoTracking()
            .Where(r => r.Enabled)
            .ToListAsync(cancellationToken);

        LogBlueprintSyncStarting(logger, repos.Count);

        foreach (var repo in repos)
        {
            try
            {
                await syncService.SyncRepositoryStagedAsync(repo.Id, fetchWhenRevisionUnknown: false, cancellationToken);
                LogBlueprintRepoSynced(logger, repo.Id, repo.Name);
            }
            catch (BlueprintRepositorySyncInProgressException)
            {
                LogBlueprintRepoSyncSkipped(logger, repo.Id, repo.Name);
            }
            catch (Exception ex)
            {
                try
                {
                    if (await syncService.RecordSyncFailureAsync(repo.Id, ex, cancellationToken))
                        logger.LogError(ex, "Error syncing blueprint repository {RepoId} ({Name}).", repo.Id, repo.Name);
                    else
                        LogRepoRemovedDuringSync(logger, repo.Id, repo.Name);
                }
                catch (Exception saveEx)
                {
                    logger.LogError(ex, "Error syncing blueprint repository {RepoId} ({Name}).", repo.Id, repo.Name);
                    logger.LogError(saveEx, "Error saving sync error state for repository {RepoId}.", repo.Id);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Blueprint sync: syncing {Count} enabled repositories.")]
    private static partial void LogBlueprintSyncStarting(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Blueprint repo {RepoId} ({Name}) synced successfully (atomic).")]
    private static partial void LogBlueprintRepoSynced(ILogger logger, Guid repoId, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Blueprint repo {RepoId} ({Name}) is being synced elsewhere; skipped this cycle.")]
    private static partial void LogBlueprintRepoSyncSkipped(ILogger logger, Guid repoId, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Blueprint repo {RepoId} ({Name}) was removed during its sync; nothing recorded.")]
    private static partial void LogRepoRemovedDuringSync(ILogger logger, Guid repoId, string name);
}
