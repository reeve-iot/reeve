using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallCounts(ReeveDbContext db, ILogger<PluginRepositoryService> logger)
{
    public async Task IncrementInstallCountAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO integration.plugin_install_counts ("RepositoryId", "Version", "Count")
             VALUES ({repositoryId}, {version}, 1)
             ON CONFLICT ("RepositoryId", "Version")
             DO UPDATE SET "Count" = integration.plugin_install_counts."Count" + 1
             """, cancellationToken);
    }

    public async Task TryIncrementInstallCountAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        try
        {
            await IncrementInstallCountAsync(repositoryId, version, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Plugin install: bumping the install count for repository {RepositoryId} version {Version} failed (best-effort); the install itself succeeded.",
                repositoryId, version);
        }
    }
}
