using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintInstallHistoryWriter(
    ReeveDbContext db,
    ISystemClock clock,
    IObjectStorageProvider objectStorageProvider,
    IOptions<BlueprintMarketplaceOptions> marketplaceOptions,
    ILogger logger)
{
    public BlueprintInstall? StageVersionMove(BlueprintInstallation installation, string versionBefore, string versionAfter) =>
        BlueprintInstallHistory.StageVersionMove(db, clock, installation, versionBefore, versionAfter);

    public async Task<MarketplaceInstallSnapshot?> ReadSnapshotAsync(BlueprintInstall install, CancellationToken cancellationToken)
    {
        var bytes = await objectStorageProvider.ForCore("blueprint-marketplace")
            .GetBytesAsync(install.ObjectStorageKey, cancellationToken);
        if (bytes is null)
            return null;

        try
        {
            return JsonSerializer.Deserialize<MarketplaceInstallSnapshot>(bytes, BlueprintJson.CaseInsensitive);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task WriteSnapshotAsync(
        BlueprintInstall? historyRow, string contentJson, string bindingsJson, CancellationToken cancellationToken)
    {
        if (historyRow is null)
            return;

        await BlueprintInstallHistory.WriteSnapshotAsync(
            objectStorageProvider.ForCore("blueprint-marketplace"), historyRow,
            new MarketplaceInstallSnapshot(contentJson, bindingsJson), cancellationToken);
    }

    public async Task PruneAsync(BlueprintInstall? historyRow, BlueprintInstallation installation)
    {
        if (historyRow is null)
            return;

        try
        {
            await BlueprintInstallHistory.PruneAsync(
                db, clock, marketplaceOptions.Value.KeepLastVersions, installation.RepositoryId, installation.BlueprintId,
                installation.InstalledByUserId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pruning the install history of blueprint {BlueprintId} failed.", installation.BlueprintId);
        }
    }
}
