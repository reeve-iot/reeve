using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginRepositorySyncJob(
    IServiceScopeFactory scopeFactory,
    IOptions<PluginsOptions> options,
    TimeProvider time,
    ILogger<PluginRepositorySyncJob> logger) : IOwnedJob
{
    public const string Key = "plugin-repository-sync";

    internal TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(20);

    private readonly TimeSpan syncInterval = TimeSpan.FromHours(options.Value.SyncIntervalHours > 0 ? options.Value.SyncIntervalHours : 6);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        try
        {
            await Task.Delay(StartDelay, time, stop);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stop.IsCancellationRequested)
        {
            try
            {
                await SyncAllRepositoriesAsync(context, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (OwnershipLostException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Plugin repository sync job outer loop error.");
            }

            try
            {
                await Task.Delay(syncInterval, time, stop);
            }
            catch (OperationCanceledException) { }
        }
    }

    internal async Task SyncAllRepositoriesAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        context.EnsureOwner();
        List<Guid> repos;
        using (var listScope = scopeFactory.CreateScope())
        {
            var db = listScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            repos = await db.PluginRepositories
                .Where(r => r.IsEnabled)
                .Select(r => r.Id)
                .ToListAsync(cancellationToken);
        }

        LogPluginSyncSchedulingEnabledRepositories(logger, repos.Count);

        foreach (var repoId in repos)
        {
            context.EnsureOwner();
            try
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
                await service.SyncWithLockAsync(repoId, actorUserId: null, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Plugin sync: unhandled error syncing repo {RepoId}.", repoId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: scheduling {Count} enabled repositories.")]
    private static partial void LogPluginSyncSchedulingEnabledRepositories(ILogger logger, int count);
}
