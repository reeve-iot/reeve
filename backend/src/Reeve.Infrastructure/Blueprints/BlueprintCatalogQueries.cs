using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintCatalogQueries(
    ReeveDbContext db,
    BlueprintCacheBlobs blobs,
    BlueprintScriptGate scriptGate)
{
    public async Task<IReadOnlyCollection<BlueprintSummaryDto>> ListAsync(
        string? tag, Guid? repoId, string? trust, string? search,
        Guid? currentUserId, CancellationToken cancellationToken)
    {
        var entries = await EnabledEntriesAsync(repoId, trust, cancellationToken);
        var installationMap = await LatestInstallationsAsync(currentUserId, cancellationToken);

        var withdrawals = await IndexWithdrawals.LoadAsync(db, entries.Select(e => e.Repository.OwnerIndexId), cancellationToken);
        var result = new List<BlueprintSummaryDto>();
        foreach (var entry in entries)
        {
            var manifestEntry = await blobs.ReadManifestAsync(entry.ManifestKey, cancellationToken);
            if (manifestEntry == null || !Matches(manifestEntry, tag, search))
                continue;

            installationMap.TryGetValue((entry.RepositoryId, entry.BlueprintId), out var installation);
            var listing = withdrawals.Of(entry.Repository, entry.BlueprintId);

            result.Add(new BlueprintSummaryDto(
                entry.BlueprintId,
                entry.RepositoryId,
                entry.Repository.Name,
                entry.Repository.TrustLevel.ToString(),
                manifestEntry.Name,
                entry.Version,
                manifestEntry.Tags ?? [],
                manifestEntry.Author,
                manifestEntry.Description,
                entry.IsTampered,
                installation?.InstalledVersion,
                listing.OffersUpdate(installation?.InstalledVersion, entry.Version),
                listing.IsWithdrawn(entry.Version),
                listing.IsWithdrawn(installation?.InstalledVersion)));
        }

        return result;
    }

    public async Task<BlueprintDetailsDto> GetDetailsAsync(Guid repoId, string blueprintId, Guid? currentUserId, CancellationToken cancellationToken)
    {
        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId, cancellationToken)
            ?? throw new BlueprintNotFoundException(blueprintId);

        var manifestEntry = await blobs.ReadManifestAsync(entry.ManifestKey, cancellationToken);
        var contentJson = await blobs.ReadAsync(entry.ContentKey, cancellationToken);

        if (manifestEntry == null)
            throw new BlueprintNotFoundException(blueprintId);

        var installation = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == blueprintId)
            .Where(i => !currentUserId.HasValue || i.InstalledByUserId == currentUserId.Value)
            .OrderByDescending(i => i.InstalledUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var listing = (await IndexWithdrawals.LoadAsync(db, [entry.Repository.OwnerIndexId], cancellationToken))
            .Of(entry.Repository, entry.BlueprintId);

        var (hasCSharp, scriptNodeIds) = scriptGate.DetectScriptNodes(contentJson ?? "{}");

        return new BlueprintDetailsDto(
            entry.BlueprintId,
            entry.RepositoryId,
            entry.Repository.Name,
            entry.Repository.TrustLevel.ToString(),
            manifestEntry.Name,
            entry.Version,
            manifestEntry.Tags ?? [],
            manifestEntry.MinPlatformVersion,
            manifestEntry.Author,
            manifestEntry.Description,
            entry.IsTampered,
            installation?.InstalledVersion,
            listing.OffersUpdate(installation?.InstalledVersion, entry.Version),
            contentJson ?? "{}",
            hasCSharp,
            scriptNodeIds,
            InputsSchemaJson(contentJson),
            listing.IsWithdrawn(entry.Version),
            listing.IsWithdrawn(installation?.InstalledVersion));
    }

    private async Task<List<BlueprintCacheEntry>> EnabledEntriesAsync(Guid? repoId, string? trust, CancellationToken cancellationToken)
    {
        var query = db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .Where(e => e.Repository.Enabled)
            .AsQueryable();

        if (repoId.HasValue)
            query = query.Where(e => e.RepositoryId == repoId.Value);

        if (!string.IsNullOrWhiteSpace(trust) && Enum.TryParse<BlueprintTrustLevel>(trust, ignoreCase: true, out var trustLevel))
            query = query.Where(e => e.Repository.TrustLevel == trustLevel);

        return await query.ToListAsync(cancellationToken);
    }

    private async Task<Dictionary<(Guid RepositoryId, string BlueprintId), BlueprintInstallation>> LatestInstallationsAsync(
        Guid? currentUserId, CancellationToken cancellationToken)
    {
        var installationsQuery = db.BlueprintInstallations
            .AsNoTracking()
            .AsQueryable();

        if (currentUserId.HasValue)
            installationsQuery = installationsQuery.Where(i => i.InstalledByUserId == currentUserId.Value);

        var installations = await installationsQuery.ToListAsync(cancellationToken);

        return installations
            .GroupBy(i => (i.RepositoryId, i.BlueprintId))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.InstalledUtc).First());
    }

    private static bool Matches(BlueprintManifestEntry manifestEntry, string? tag, string? search)
    {
        if (!string.IsNullOrWhiteSpace(tag) && (manifestEntry.Tags == null || !manifestEntry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
            return false;

        if (string.IsNullOrWhiteSpace(search))
            return true;

        return manifestEntry.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            (manifestEntry.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string? InputsSchemaJson(string? contentJson)
    {
        if (contentJson == null)
            return null;

        try
        {
            using var contentDoc = JsonDocument.Parse(contentJson);
            return contentDoc.RootElement.TryGetProperty("inputs", out var inputsEl) ? inputsEl.GetRawText() : null;
        }
        catch
        {
            return null;
        }
    }
}
