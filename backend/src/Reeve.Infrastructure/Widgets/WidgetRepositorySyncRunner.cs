using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Widgets;

public sealed partial class WidgetRepositorySyncRunner(
    IServiceScopeFactory scopeFactory,
    ISafeModeState safeModeState,
    ILogger<WidgetRepositorySyncRunner> logger)
{
    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            logger.LogInformation("Safe mode is active. Widget sync is idle.");
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var syncService = scope.ServiceProvider.GetRequiredService<WidgetRepositoryService>();

        var repos = await db.WidgetRepositories
            .Where(r => r.Enabled)
            .ToListAsync(cancellationToken);

        LogWidgetSyncStarting(logger, repos.Count);

        foreach (var repo in repos)
        {
            try
            {
                await syncService.SyncRepositoryInternalAsync(repo, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                LogWidgetRepoSynced(logger, repo.Id, repo.Name);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error syncing widget repository {RepoId} ({Name}).", repo.Id, repo.Name);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (Exception saveEx)
                {
                    logger.LogError(saveEx, "Error saving sync error state for repository {RepoId}.", repo.Id);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Widget sync: syncing {Count} enabled repositories.")]
    private static partial void LogWidgetSyncStarting(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Widget repo {RepoId} ({Name}) synced successfully.")]
    private static partial void LogWidgetRepoSynced(ILogger logger, Guid repoId, string name);
}
