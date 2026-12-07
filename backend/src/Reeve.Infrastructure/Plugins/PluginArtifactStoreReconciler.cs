using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public readonly record struct PluginArtifactStoreReconcileResult(int ObjectsStored);

public sealed partial class PluginArtifactStoreReconciler(
    IServiceScopeFactory scopeFactory,
    IPluginStoredArtifactPopulator populator,
    ISafeModeState safeModeState,
    ILogger<PluginArtifactStoreReconciler> logger)
{
    public async Task<PluginArtifactStoreReconcileResult> RunCycleAsync(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            logger.LogInformation("Safe mode is active. Skipping the plugin artifact store reconcile.");
            return default;
        }

        List<PluginArtifactCoordinate> coordinates;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            coordinates = await PluginArtifactBootReconciler
                .ReadInstalledCoordinatesAsync(db, cancellationToken)
                .ConfigureAwait(false);
        }

        var stored = await PopulateStoredArtifactsAsync(populator, coordinates, logger, cancellationToken)
            .ConfigureAwait(false);

        if (stored > 0)
        {
            LogPluginArtifactStoreReconcileStored(logger, stored);
        }

        return new PluginArtifactStoreReconcileResult(stored);
    }

    internal static async Task<int> PopulateStoredArtifactsAsync(
        IPluginStoredArtifactPopulator populator,
        IReadOnlyList<PluginArtifactCoordinate> coordinates,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var stored = 0;
        foreach (var coordinate in coordinates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await populator
                    .TryPopulateStoredArtifactAsync(coordinate.RepositoryId, coordinate.Version, cancellationToken)
                    .ConfigureAwait(false))
                {
                    stored++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Plugin artifact store: could not give the cluster a copy of the artifact recorded for plugin '{PluginTypeId}' (repository {RepositoryId}, version {Version}). The plugin keeps running from local storage; a replica with none still re-pulls from the repository.",
                    coordinate.PluginTypeId,
                    coordinate.RepositoryId,
                    coordinate.Version);
            }
        }

        return stored;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin artifact store reconcile: stored {Stored} cluster-wide artifact copy/copies.")]
    private static partial void LogPluginArtifactStoreReconcileStored(ILogger logger, int stored);
}
