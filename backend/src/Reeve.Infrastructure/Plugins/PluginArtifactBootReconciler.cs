using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public readonly record struct PluginArtifactCoordinate(Guid RepositoryId, string PluginTypeId, string Version);

public sealed partial class PluginArtifactBootReconciler(
    IServiceScopeFactory scopeFactory,
    IPluginArtifactRePull rePull,
    ILogger<PluginArtifactBootReconciler> logger)
{
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        List<PluginArtifactCoordinate> coordinates;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            coordinates = await ReadInstalledCoordinatesAsync(db, cancellationToken).ConfigureAwait(false);
        }

        if (coordinates.Count == 0)
            return 0;

        return await EnsureArtifactsPresentAsync(rePull, coordinates, logger, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<List<PluginArtifactCoordinate>> ReadInstalledCoordinatesAsync(
        ReeveDbContext db, CancellationToken cancellationToken) =>
        await db.PluginInstallations
            .AsNoTracking()
            .Select(i => new PluginArtifactCoordinate(i.RepositoryId, i.PluginTypeId, i.InstalledVersion))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public static async Task<int> EnsureArtifactsPresentAsync(
        IPluginArtifactRePull rePull,
        IReadOnlyList<PluginArtifactCoordinate> coordinates,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var restored = 0;
        foreach (var coordinate in coordinates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await rePull.EnsureArtifactPresentAsync(coordinate.RepositoryId, coordinate.Version, cancellationToken)
                    .ConfigureAwait(false);
                restored++;
            }
            catch (PluginInstallFailedException ex) when (IsPermanentSourceLoss(ex.Reason))
            {
                logger.LogError(
                    ex,
                    "Plugin self-heal: the installed record for plugin '{PluginTypeId}' (repository {RepositoryId}, version {Version}) points at a source that no longer exists ({Reason}); continuing boot. This does NOT recover on its own and repeats every boot on every replica. A replica that already holds the artifact keeps running the plugin; one that does not cannot obtain it. Re-adding the repository mints a NEW id and does not adopt this record; installing the plugin again from a reachable source is what replaces it.",
                    coordinate.PluginTypeId,
                    coordinate.RepositoryId,
                    coordinate.Version,
                    ex.Reason);
            }
            catch (PluginInstallFailedException ex) when (ex.Reason == Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredCode)
            {
                LogSelfHealRefusedSignatureRetired(logger, coordinate.PluginTypeId, coordinate.RepositoryId, coordinate.Version, ex.Reason);
            }
            catch (PluginInstallFailedException ex) when (ex.Reason == PluginRepositoryService.InstalledDigestChangedReason)
            {
                LogSelfHealSkippedChangedDigest(logger, coordinate.PluginTypeId, coordinate.RepositoryId, coordinate.Version);
            }
            catch (PluginInstallFailedException ex) when (ex.Reason == PluginInstallFailedException.PluginDirectoryNotWritableReason)
            {
                LogSelfHealRefusedDirectoryNotWritable(logger, coordinate.PluginTypeId, coordinate.RepositoryId, coordinate.Version, ex.Reason, ex.Message);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                logger.LogWarning(
                    ex,
                    "Plugin self-heal: could not restore the installed artifact for plugin '{PluginTypeId}' (repository {RepositoryId}, version {Version}); continuing boot. The plugin will be unavailable until its source is reachable.",
                    coordinate.PluginTypeId,
                    coordinate.RepositoryId,
                    coordinate.Version);
            }
        }

        return restored;
    }

    private static bool IsPermanentSourceLoss(string reason) =>
        reason is "repository_not_found" or "release_not_found";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin self-heal: plugin '{PluginTypeId}' (repository {RepositoryId}, version {Version}) is refused ({Reason}): it was signed before the SDK split with an algorithm Reeve no longer accepts, so it is not restored and does not load on any replica. Update the plugin to a release signed with ML-DSA-65; continuing boot.")]
    private static partial void LogSelfHealRefusedSignatureRetired(ILogger logger, string pluginTypeId, Guid repositoryId, string version, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin self-heal: plugin '{PluginTypeId}' (repository {RepositoryId}, version {Version}) is not restored on this replica ({Reason}) and stays unavailable here until the plugin folder can be written; continuing boot. {Refusal}")]
    private static partial void LogSelfHealRefusedDirectoryNotWritable(ILogger logger, string pluginTypeId, Guid repositoryId, string version, string reason, string refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin self-heal: plugin '{PluginTypeId}' (repository {RepositoryId}, version {Version}) is not pulled on this replica because its repository serves other bytes than the installation record names; the replica keeps only the files it already holds, if any; continuing boot.")]
    private static partial void LogSelfHealSkippedChangedDigest(ILogger logger, string pluginTypeId, Guid repositoryId, string version);
}
