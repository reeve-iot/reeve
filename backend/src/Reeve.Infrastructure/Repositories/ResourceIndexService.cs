using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Infrastructure.Security;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Repositories;

internal sealed class ResourceIndexService(
    ReeveDbContext db,
    RepositoryHostPolicy hostPolicy,
    IRepositorySyncs repositorySyncs,
    ResourceIndexMaterializationService materialization,
    IAuditWriter auditWriter,
    SsrfGuard ssrfGuard,
    IBlockedEgressRecorder blockedEgressRecorder,
    ISystemClock clock,
    IFeatureConfig<IndexesConfig> indexesConfig,
    ManagedIndexRows managedRows) : IResourceIndexService
{
    private const string ResourceIndexAuditEntity = "ResourceIndex";

    private void ValidateIndexUrl(string url)
    {
        try
        {
            ssrfGuard.ValidateUrl(url);
        }
        catch (SsrfBlockedException ex)
        {
            blockedEgressRecorder.Record(new BlockedEgressSignal(
                Host: ex.Host,
                Port: ex.Port,
                Scheme: Uri.TryCreate(url, UriKind.Absolute, out var blockedUri) ? blockedUri.Scheme : null,
                ResolvedIp: ex.ResolvedIp?.ToString(),
                Reason: ex.Reason.ToString(),
                Subsystem: "core:resource-index",
                PluginTypeId: null,
                PluginInstanceId: null,
                WorkflowExecutionId: null,
                ActorUserId: null));
            throw new InvalidResourceIndexUrlException(url, detail: ex.RefusalDetail);
        }

        if (!hostPolicy.IsAllowed(url))
        {
            throw new InvalidResourceIndexUrlException(url, detail: RepositoryHostPolicy.RefusalDetail(url));
        }
    }
    public async Task<IReadOnlyCollection<ResourceIndexDto>> GetIndexesAsync(CancellationToken cancellationToken = default)
    {
        var indexes = await db.ResourceIndexes.AsNoTracking().OrderByDescending(i => i.Priority).ThenBy(i => i.Name).ToListAsync(cancellationToken);
        var counts = await db.ResourceIndexEntries.AsNoTracking()
            .GroupBy(e => e.IndexId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        if (indexesConfig.IsManaged && indexesConfig.TryGet() is { } declared)
            return MapManaged(indexes, declared, counts);

        return indexes.Select(i => MapToDto(i, counts.GetValueOrDefault(i.Id))).ToArray();
    }

    private static ResourceIndexDto[] MapManaged(IReadOnlyList<ResourceIndex> rows, IndexesConfig declared, IReadOnlyDictionary<Guid, int> counts)
    {
        var byId = rows.ToDictionary(r => r.Id);
        return declared.Indexes
            .Select(index => byId.TryGetValue(index.Id, out var row)
                ? MapToDto(row, counts.GetValueOrDefault(row.Id)) with { CredentialId = null, Enabled = index.Enabled }
                : new ResourceIndexDto(index.Id, index.Name, index.Url, index.Branch, index.Priority, null, index.Enabled,
                    null, null, null, null, 0, Guid.Empty, DateTimeOffset.MinValue))
            .OrderByDescending(i => i.Priority).ThenBy(i => i.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool SameUrl(string left, string right)
    {
        if (!Uri.TryCreate(left, UriKind.Absolute, out var a) || !Uri.TryCreate(right, UriKind.Absolute, out var b))
            return string.Equals(left, right, StringComparison.Ordinal);
        return a.Scheme == b.Scheme
            && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port
            && string.Equals(a.AbsolutePath.TrimEnd('/'), b.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal)
            && a.Query == b.Query;
    }

    private static void RefuseUnscopedCredential(string url, Guid? credentialId)
    {
        if (credentialId is not null && !RepositoryAuthorization.IsHttps(url))
            throw new InvalidResourceIndexUrlException(
                url, RepositoryAuthorization.UnscopedCredentialReason, RepositoryAuthorization.UnscopedCredentialDetail);
    }

    public async Task<ResourceIndexDto> AddIndexAsync(Guid userId, AddResourceIndexRequest request, CancellationToken cancellationToken = default)
    {
        indexesConfig.EnsureWritable();
        RefuseUnscopedCredential(request.Url, request.CredentialId);
        ValidateIndexUrl(request.Url);
        await RepositoryAuthorization.EnsureCredentialHostCoversAsync(db, request.CredentialId, request.Url, cancellationToken);

        var index = new ResourceIndex(
            Guid.NewGuid(), request.Name, request.Url,
            string.IsNullOrWhiteSpace(request.Branch) ? "main" : request.Branch,
            request.Priority ?? 0, request.CredentialId, userId, clock.UtcNow);

        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync(cancellationToken);
        await auditWriter.WriteAsync(new AuditEntry(userId, "resource_index.created", ResourceIndexAuditEntity, index.Id, new { index.Name, index.Url }), cancellationToken);

        return MapToDto(index, 0);
    }

    public async Task<ResourceIndexDto> UpdateIndexAsync(Guid userId, Guid indexId, UpdateResourceIndexRequest request, CancellationToken cancellationToken = default)
    {
        indexesConfig.EnsureWritable();
        var index = await db.ResourceIndexes.FirstOrDefaultAsync(i => i.Id == indexId, cancellationToken)
            ?? throw new ResourceIndexNotFoundException(indexId);

        var credentialId = request.ClearCredential == true ? null : request.CredentialId ?? index.CredentialId;
        RefuseUnscopedCredential(string.IsNullOrWhiteSpace(request.Url) ? index.Url : request.Url, credentialId);

        if (!string.IsNullOrWhiteSpace(request.Url))
            ValidateIndexUrl(request.Url);
        var resultingUrl = string.IsNullOrWhiteSpace(request.Url) ? index.Url : request.Url;
        if (credentialId is not null && (credentialId != index.CredentialId || !SameUrl(resultingUrl, index.Url)))
            await RepositoryAuthorization.EnsureCredentialHostCoversAsync(db, credentialId, resultingUrl, cancellationToken);

        index.UpdateSettings(
            string.IsNullOrWhiteSpace(request.Name) ? index.Name : request.Name,
            request.Priority ?? index.Priority,
            credentialId,
            request.Enabled ?? index.Enabled);

        if (!string.IsNullOrWhiteSpace(request.Url) || !string.IsNullOrWhiteSpace(request.Branch))
        {
            index.UpdateSource(
                string.IsNullOrWhiteSpace(request.Url) ? index.Url : request.Url,
                string.IsNullOrWhiteSpace(request.Branch) ? index.Branch : request.Branch);
        }

        await db.SaveChangesAsync(cancellationToken);

        await materialization.PropagateIndexSettingsAsync(index, cancellationToken);
        _ = repositorySyncs.StartDueAsync();

        await auditWriter.WriteAsync(new AuditEntry(userId, "resource_index.updated", ResourceIndexAuditEntity, index.Id, new { index.Name, index.Enabled, index.Priority }), cancellationToken);

        var count = await db.ResourceIndexEntries.CountAsync(e => e.IndexId == index.Id, cancellationToken);
        return MapToDto(index, count);
    }

    public async Task DeleteIndexAsync(Guid userId, Guid indexId, CancellationToken cancellationToken = default)
    {
        indexesConfig.EnsureWritable();
        var index = await db.ResourceIndexes.FirstOrDefaultAsync(i => i.Id == indexId, cancellationToken)
            ?? throw new ResourceIndexNotFoundException(indexId);

        await materialization.RemoveAllForIndexAsync(indexId, cancellationToken);

        db.ResourceIndexes.Remove(index);
        await db.SaveChangesAsync(cancellationToken);
        await auditWriter.WriteAsync(new AuditEntry(userId, "resource_index.deleted", ResourceIndexAuditEntity, indexId, new { index.Name }), cancellationToken);
    }

    public async Task SyncIndexAsync(Guid userId, Guid indexId, CancellationToken cancellationToken = default)
    {
        if (managedRows.IsManaged)
        {
            if (managedRows.Declared(indexId) is null) throw new ResourceIndexNotFoundException(indexId);
            await managedRows.EnsureRowAsync(indexId, userId, cancellationToken);
        }

        var exists = await db.ResourceIndexes.AsNoTracking().AnyAsync(i => i.Id == indexId, cancellationToken);
        if (!exists) throw new ResourceIndexNotFoundException(indexId);

        var result = await repositorySyncs.SyncAsync(
            RepositorySyncKind.Index, indexId, userId, RepositorySyncTrigger.Requested, cancellationToken);
        result.ThrowIfNotSynced(() => new ResourceIndexNotFoundException(indexId));
        await auditWriter.WriteAsync(new AuditEntry(userId, "resource_index.synced", ResourceIndexAuditEntity, indexId, null), cancellationToken);
    }

    private static ResourceIndexDto MapToDto(ResourceIndex i, int entryCount) =>
        new(i.Id, i.Name, i.Url, i.Branch, i.Priority, i.CredentialId, i.Enabled,
            i.ETag, i.LastGeneratedAtUtc, i.LastSyncedAtUtc, i.LastSyncError, entryCount,
            i.CreatedByUserId, i.CreatedAtUtc);
}
