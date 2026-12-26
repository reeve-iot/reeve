using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Infrastructure.Repositories;

internal sealed partial class ResourceIndexSyncService(
    ReeveDbContext db,
    IHttpClientFactory httpClientFactory,
    IRepositoryCredentialStore credentialStore,
    RepositoryHostPolicy hostPolicy,
    ResourceIndexMaterializationService materialization,
    Reeve.Application.Plugins.IPluginRepositoryService pluginRepositories,
    Reeve.Application.Blueprints.IBlueprintRepositoryService blueprintRepositories,
    Reeve.Application.Widgets.IWidgetRepositoryService widgetRepositories,
    ISystemClock clock,
    ILogger<ResourceIndexSyncService> logger)
{
    public async Task SyncAsync(Guid indexId, CancellationToken cancellationToken = default)
    {
        var index = await db.ResourceIndexes.FirstOrDefaultAsync(i => i.Id == indexId, cancellationToken)
            ?? throw new ResourceIndexNotFoundException(indexId);

        Exception? failure = null;
        IndexFetch fetch = default;
        try { fetch = await SyncInternalAsync(index, cancellationToken); }
        catch (Exception ex) { failure = ex; }

        try
        {
            await db.SaveChangesAsync(failure is null ? cancellationToken : CancellationToken.None);
        }
        catch (DbUpdateException saveFailure) when (saveFailure.InnerException is Npgsql.PostgresException { SqlState: var state }
                                                    && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal)))
        {
            await RecordSaveFailureAsync(indexId, failure, saveFailure, cancellationToken);
            throw failure ?? saveFailure;
        }

        if (failure == null && fetch.Changed)
        {
            ResourceIndexMaterializationService.MaterializeResult materialized;
            try
            {
                materialized = await materialization.MaterializeAsync(index, cancellationToken);
                index.MarkSyncSuccess(fetch.ETag, null, clock.UtcNow);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Materializing resource index {IndexId} ({Name}) failed after a successful entry sync; the next sync fetches it again.",
                    index.Id, index.Name);
                if (!cancellationToken.IsCancellationRequested)
                    await RecordMaterializationFailureAsync(indexId, ex, cancellationToken);
                return;
            }
            await TriggerAsync(index, materialized, cancellationToken);
        }

        if (failure == null && !fetch.Changed)
            await TriggerAsync(index, await FindUnsyncedRepositoriesAsync(index.Id, cancellationToken), cancellationToken);

        if (failure != null) throw failure;
    }

    internal readonly record struct IndexFetch(bool Changed, string? ETag);

    private async Task RecordSaveFailureAsync(Guid indexId, Exception? syncFailure, DbUpdateException saveFailure, CancellationToken cancellationToken)
    {
        logger.LogError(saveFailure, "Saving the sync of resource index {IndexId} failed.", indexId);
        db.ChangeTracker.Clear();
        var index = await db.ResourceIndexes.FirstOrDefaultAsync(i => i.Id == indexId, cancellationToken);
        if (index == null) return;
        index.MarkSyncError(
            syncFailure?.Message ?? $"Saving the index entries failed: {(saveFailure.InnerException ?? saveFailure).Message}",
            clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordMaterializationFailureAsync(Guid indexId, Exception failure, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var index = await db.ResourceIndexes.FirstOrDefaultAsync(i => i.Id == indexId, cancellationToken);
        if (index == null) return;
        index.MarkSyncError(
            $"Materializing the index entries failed: {(failure.InnerException ?? failure).Message}", clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<ResourceIndexMaterializationService.MaterializeResult> FindUnsyncedRepositoriesAsync(
        Guid indexId, CancellationToken cancellationToken) =>
        new(
            await db.PluginRepositories
                .Where(r => r.OwnerIndexId == indexId && r.IsEnabled && (r.LastSyncedAtUtc == null || r.LastSyncError != null))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken),
            await db.BlueprintRepositories
                .Where(r => r.OwnerIndexId == indexId && r.Enabled && (r.LastFetchedUtc == null || r.LastSyncError != null))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken),
            await db.WidgetRepositories
                .Where(r => r.OwnerIndexId == indexId && r.Enabled && (r.LastFetchedUtc == null || r.LastSyncError != null))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken),
            []);

    private async Task TriggerAsync(ResourceIndex index, ResourceIndexMaterializationService.MaterializeResult result, CancellationToken cancellationToken)
    {
        foreach (var repoId in result.PluginRepoIds)
        {
            try { await pluginRepositories.SyncRepositorySystemAsync(repoId, cancellationToken); }
            catch (Exception ex) { logger.LogWarning(ex, "Index {IndexId}: child plugin repo {RepoId} sync failed.", index.Id, repoId); }
        }
        foreach (var repoId in result.BlueprintRepoIds)
        {
            try { await blueprintRepositories.SyncRepositoryAsync(null, repoId, CapabilityCaller.System, cancellationToken); }
            catch (Exception ex) { logger.LogWarning(ex, "Index {IndexId}: child blueprint repo {RepoId} sync failed.", index.Id, repoId); }
        }
        foreach (var repoId in result.WidgetRepoIds)
        {
            try { await widgetRepositories.SyncRepositoryAsync(null, repoId, CapabilityCaller.System, cancellationToken); }
            catch (Exception ex) { logger.LogWarning(ex, "Index {IndexId}: child widget repo {RepoId} sync failed.", index.Id, repoId); }
        }
    }

    internal async Task<IndexFetch> SyncInternalAsync(ResourceIndex index, CancellationToken cancellationToken)
    {
        var credentialWithheld = index.CredentialId is not null && !RepositoryAuthorization.IsHttps(index.Url);
        try
        {
            if (!hostPolicy.IsAllowed(index.Url))
                throw new InvalidOperationException($"Index host is not on the allowlist: {index.Url}");

            var client = httpClientFactory.CreateClient("resource-index");
            using var request = new HttpRequestMessage(HttpMethod.Get, index.Url);
            if (!string.IsNullOrWhiteSpace(index.ETag))
                request.Headers.TryAddWithoutValidation("If-None-Match", index.ETag);

            if (index.CredentialId is Guid credentialId && !credentialWithheld)
            {
                var token = await credentialStore.GetTokenAsync(credentialId, cancellationToken);
                RepositoryAuthorization.ApplyToIndexRequest(request, index.Url, token);
            }

            using var response = await client.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                index.MarkSyncSuccess(index.ETag, index.LastGeneratedAtUtc, clock.UtcNow);
                return new IndexFetch(false, null);
            }

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var manifest = IndexManifestParser.Parse(body);

            var existing = await db.ResourceIndexEntries
                .Where(e => e.IndexId == index.Id)
                .ToListAsync(cancellationToken);
            db.ResourceIndexEntries.RemoveRange(existing);

            var now = clock.UtcNow;
            foreach (var entry in manifest.Entries)
            {
                db.ResourceIndexEntries.Add(new ResourceIndexEntry(
                    Guid.NewGuid(), index.Id, entry.Type, entry.Id, entry.Source, entry.Repo,
                    entry.Ref, entry.Version, entry.Digest, entry.Yanked, entry.Reason, now));
            }

            index.SetPublisherKey(manifest.Publisher?.PublicKeyMlDsa65, manifest.Publisher?.SignedBy);
            if (manifest.PublisherWarning != null)
                logger.LogWarning("Resource index {IndexId} ({Name}): {Warning}",
                    index.Id, index.Name, manifest.PublisherWarning);
            foreach (var warning in manifest.EntryWarnings ?? [])
                logger.LogWarning("Resource index {IndexId} ({Name}): {Warning}", index.Id, index.Name, warning);

            index.MarkSyncSuccess(null, manifest.GeneratedAtUtc, now);
            LogIndexSynced(logger, index.Id, index.Name, manifest.Entries.Count);
            return new IndexFetch(true, response.Headers.ETag?.Tag);
        }
        catch (Exception ex) when (credentialWithheld && ex is not OperationCanceledException)
        {
            var withheld = new RepositoryCredentialWithheldException(index.Url, ex);
            index.MarkSyncError(withheld.Message, clock.UtcNow);
            throw withheld;
        }
        catch (Exception ex)
        {
            index.MarkSyncError(RepositorySyncFailure.Describe(ex, cancellationToken), clock.UtcNow);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Synced resource index {IndexId} ({Name}): {Count} entries.")]
    private static partial void LogIndexSynced(ILogger logger, Guid indexId, string name, int count);
}
