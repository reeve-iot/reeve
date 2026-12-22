using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Blueprints;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintRepositorySyncUnit(
    ReeveDbContext db,
    BlueprintCacheBlobs blobs,
    BlueprintRepositoryStaging stager)
{
    public async Task SyncAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        try
        {
            await SyncStagedAsync(repositoryId, fetchWhenRevisionUnknown, cancellationToken);
        }
        catch (Exception ex) when (ex is not BlueprintRepositoryNotFoundException)
        {
            db.ChangeTracker.Clear();
            if (!await RecordSyncFailureAsync(repositoryId, RepositorySyncFailure.Describe(ex, cancellationToken)))
                throw new BlueprintRepositoryNotFoundException(repositoryId);
            throw;
        }
    }

    private async Task SyncStagedAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        var repo = await db.BlueprintRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repositoryId);
        await DiscardStaleStagingAsync(repo.Id, cancellationToken);

        using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await stager.SyncToStagingAsync(db, repo, fetchWhenRevisionUnknown, cancellationToken);

            if (result.Outcome == BlueprintStagingSyncOutcome.Unchanged)
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            var swap = await SwapLiveRowsAsync(repo.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await PromoteStagedBlobsAsync(repo.Id, swap, cancellationToken);

            repo.MarkSyncSuccess(result.ResolvedSha);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await TryRollBackAsync(transaction, cancellationToken);
            throw;
        }
    }

    private async Task<bool> RecordSyncFailureAsync(Guid repositoryId, string error)
    {
        var repo = await db.BlueprintRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, CancellationToken.None);
        if (repo is null)
            return false;
        repo.MarkSyncError(error);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (DatabaseContention.IsLostOptimisticRace(ex))
        {
            return false;
        }
    }

    private sealed record LiveRowSwap(
        HashSet<string> OldBlueprintIds,
        List<BlueprintRepositoryReleaseStaging> StagingRows,
        List<BlueprintCacheEntry> NewLiveEntries);

    private async Task DiscardStaleStagingAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var staleStaging = await db.BlueprintRepositoryReleasesStagings
            .Where(s => s.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);
        if (staleStaging.Count == 0)
            return;

        foreach (var stale in staleStaging)
        {
            await blobs.Storage.DeleteAsync(stale.StagingManifestKey, cancellationToken);
            await blobs.Storage.DeleteAsync(stale.StagingContentKey, cancellationToken);
        }
        db.BlueprintRepositoryReleasesStagings.RemoveRange(staleStaging);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<LiveRowSwap> SwapLiveRowsAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var liveEntries = await db.BlueprintCacheEntries
            .Where(e => e.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);

        var oldBlueprintIds = liveEntries.Select(e => e.BlueprintId).ToHashSet(StringComparer.Ordinal);

        db.BlueprintCacheEntries.RemoveRange(liveEntries);

        var stagingRows = db.BlueprintRepositoryReleasesStagings.Local
            .Where(s => s.RepositoryId == repositoryId)
            .ToList();

        var newLiveEntries = new List<BlueprintCacheEntry>();
        foreach (var staging in stagingRows)
        {
            var liveEntry = new BlueprintCacheEntry(
                Guid.NewGuid(),
                staging.RepositoryId,
                staging.BlueprintId,
                staging.Version,
                staging.Checksum,
                staging.IsTampered,
                staging.FetchedUtc);
            db.BlueprintCacheEntries.Add(liveEntry);
            newLiveEntries.Add(liveEntry);
        }

        db.BlueprintRepositoryReleasesStagings.RemoveRange(stagingRows);

        await db.SaveChangesAsync(cancellationToken);
        return new LiveRowSwap(oldBlueprintIds, stagingRows, newLiveEntries);
    }

    private async Task PromoteStagedBlobsAsync(Guid repositoryId, LiveRowSwap swap, CancellationToken cancellationToken)
    {
        var storage = blobs.Storage;
        var newBlueprintIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < swap.StagingRows.Count; i++)
        {
            var staging = swap.StagingRows[i];
            var live = swap.NewLiveEntries[i];
            newBlueprintIds.Add(staging.BlueprintId);

            var manifestBytes = await storage.GetBytesAsync(staging.StagingManifestKey, cancellationToken);
            var contentBytes = await storage.GetBytesAsync(staging.StagingContentKey, cancellationToken);

            if (manifestBytes != null)
                await storage.PutBytesAsync(live.ManifestKey, manifestBytes, options: null, cancellationToken);
            if (contentBytes != null)
                await storage.PutBytesAsync(live.ContentKey, contentBytes, options: null, cancellationToken);

            await storage.DeleteAsync(staging.StagingManifestKey, cancellationToken);
            await storage.DeleteAsync(staging.StagingContentKey, cancellationToken);
        }

        foreach (var removedBlueprintId in swap.OldBlueprintIds.Where(id => !newBlueprintIds.Contains(id)))
        {
            await storage.DeleteAsync($"{repositoryId}/{removedBlueprintId}/manifest", cancellationToken);
            await storage.DeleteAsync($"{repositoryId}/{removedBlueprintId}/content", cancellationToken);
        }
    }

    private static async Task<bool> TryRollBackAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            await transaction.RollbackAsync(cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
