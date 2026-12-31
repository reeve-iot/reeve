using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintEntryGate(
    ReeveDbContext db,
    BlueprintCacheBlobs blobs,
    BlueprintScriptGate scriptGate,
    IOptions<BlueprintsOptions> options)
{
    public async Task<BlueprintCacheEntry> FindAsync(Guid repoId, string blueprintId, CancellationToken cancellationToken) =>
        await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId, cancellationToken)
            ?? throw new BlueprintNotFoundException(blueprintId);

    public async Task<BlueprintGatedContent> GateAsync(
        Guid userId, BlueprintCacheEntry entry, bool approveScripts, string operation, CancellationToken cancellationToken)
    {
        var maxContentBytes = options.Value.EffectiveMaxManifestSizeBytes;
        var contentJson = entry.IsTampered ? null : await blobs.ReadAsync(entry.ContentKey, cancellationToken);
        return await scriptGate.GateContentAsync(
            Request(userId, entry, approveScripts, operation), maxContentBytes, entry.IsTampered, contentJson, cancellationToken);
    }

    public Task<BlueprintGatedContent> GateStoredAsync(
        BlueprintGateRequest request, string? contentJson, CancellationToken cancellationToken) =>
        scriptGate.GateContentAsync(
            request, options.Value.EffectiveMaxManifestSizeBytes, isTampered: false, contentJson, cancellationToken);

    public Task<IReadOnlyCollection<string>> GateResolvedAsync(
        BlueprintGateRequest request, string? resolvedDefinitionJson, CancellationToken cancellationToken) =>
        scriptGate.GateScriptsAsync(request, resolvedDefinitionJson, cancellationToken);

    public Task<IReadOnlyCollection<string>> GateResolvedAsync(
        Guid userId, BlueprintCacheEntry entry, string? resolvedDefinitionJson, bool approveScripts, string operation,
        CancellationToken cancellationToken) =>
        scriptGate.GateScriptsAsync(Request(userId, entry, approveScripts, operation), resolvedDefinitionJson, cancellationToken);

    public Task<BlueprintManifestEntry?> ReadManifestAsync(BlueprintCacheEntry entry, CancellationToken cancellationToken) =>
        blobs.ReadManifestAsync(entry.ManifestKey, cancellationToken);

    public static BlueprintGateRequest Request(Guid userId, BlueprintCacheEntry entry, bool approveScripts, string operation) =>
        new(userId, entry.BlueprintId, entry.Repository.TrustLevel, approveScripts, operation);
}
