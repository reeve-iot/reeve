using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Blueprints;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

public sealed class BlueprintRepositorySyncRunner(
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

        logger.LogInformation("Blueprint sync: syncing {Count} enabled repositories.", repos.Count);

        foreach (var repo in repos)
        {
            try
            {
                await syncService.SyncRepositoryStagedAsync(repo.Id, fetchWhenRevisionUnknown: false, cancellationToken);
                logger.LogInformation("Blueprint repo {RepoId} ({Name}) synced successfully (atomic).", repo.Id, repo.Name);
            }
            catch (BlueprintRepositorySyncInProgressException)
            {
                logger.LogInformation("Blueprint repo {RepoId} ({Name}) is being synced elsewhere; skipped this cycle.", repo.Id, repo.Name);
            }
            catch (Exception ex)
            {
                try
                {
                    if (await syncService.RecordSyncFailureAsync(repo.Id, ex, cancellationToken))
                        logger.LogError(ex, "Error syncing blueprint repository {RepoId} ({Name}).", repo.Id, repo.Name);
                    else
                        logger.LogInformation("Blueprint repo {RepoId} ({Name}) was removed during its sync; nothing recorded.", repo.Id, repo.Name);
                }
                catch (Exception saveEx)
                {
                    logger.LogError(ex, "Error syncing blueprint repository {RepoId} ({Name}).", repo.Id, repo.Name);
                    logger.LogError(saveEx, "Error saving sync error state for repository {RepoId}.", repo.Id);
                }
            }
        }
    }
}
