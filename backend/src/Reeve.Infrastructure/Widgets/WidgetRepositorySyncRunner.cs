using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Application.Widgets;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;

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
        var repositorySyncs = scope.ServiceProvider.GetRequiredService<IRepositorySyncs>();

        var repos = await db.WidgetRepositories
            .AsNoTracking()
            .Where(r => r.Enabled)
            .ToListAsync(cancellationToken);

        LogWidgetSyncStarting(logger, repos.Count);

        foreach (var repo in repos)
        {
            try
            {
                var result = await repositorySyncs.SyncAsync(
                    RepositorySyncKind.Widget, repo.Id, actorUserId: null, RepositorySyncTrigger.Scheduled, cancellationToken);
                result.ThrowIfNotSynced(() => new WidgetRepositoryNotFoundException(repo.Id));
                LogWidgetRepoSynced(logger, repo.Id, repo.Name);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Error syncing widget repository {RepoId} ({Name}).", repo.Id, repo.Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Widget sync: syncing {Count} enabled repositories.")]
    private static partial void LogWidgetSyncStarting(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Widget repo {RepoId} ({Name}) synced successfully.")]
    private static partial void LogWidgetRepoSynced(ILogger logger, Guid repoId, string name);
}
