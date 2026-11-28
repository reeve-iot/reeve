using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Repositories;

internal sealed class ManagedIndexRows(
    ReeveDbContext db,
    IFeatureConfig<IndexesConfig> indexes,
    ResourceIndexMaterializationService materialization,
    ISystemClock clock)
{
    public bool IsManaged => indexes.IsManaged;

    public IndexConfig? Declared(Guid indexId) =>
        indexes.IsManaged ? indexes.TryGet()?.Indexes.FirstOrDefault(index => index.Id == indexId) : null;

    public async Task EnsureAsync(Guid creatorUserId, CancellationToken cancellationToken)
    {
        if (!indexes.IsManaged || indexes.TryGet() is not { } config) return;

        var rows = await db.ResourceIndexes.ToListAsync(cancellationToken);
        var declaredRows = new List<ResourceIndex>();
        foreach (var declared in config.Indexes)
            declaredRows.Add(Apply(await EnsureExistsAsync(rows, declared, creatorUserId, cancellationToken), declared));

        await db.SaveChangesAsync(cancellationToken);

        foreach (var row in rows.Where(r => !config.Declares(r.Id)))
        {
            if (declaredRows.FirstOrDefault(d => SameUrl(d.Url, row.Url)) is { } successor)
                await HandOverRepositoriesAsync(row.Id, successor.Id, cancellationToken);
            await DisableRepositoriesAsync(row.Id, cancellationToken);
        }

        foreach (var row in declaredRows)
            await materialization.PropagateIndexSettingsAsync(row, cancellationToken);
    }

    public async Task EnsureRowAsync(Guid indexId, Guid creatorUserId, CancellationToken cancellationToken)
    {
        if (Declared(indexId) is not { } declared) return;

        var rows = await db.ResourceIndexes.Where(r => r.Id == indexId).ToListAsync(cancellationToken);
        Apply(await EnsureExistsAsync(rows, declared, creatorUserId, cancellationToken), declared);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<ResourceIndex> EnsureExistsAsync(List<ResourceIndex> rows, IndexConfig declared, Guid creatorUserId, CancellationToken cancellationToken)
    {
        if (rows.FirstOrDefault(r => r.Id == declared.Id) is { } existing) return existing;

        var row = new ResourceIndex(declared.Id, declared.Name, declared.Url, declared.Branch, declared.Priority,
            declared.CredentialId, creatorUserId, clock.UtcNow);
        db.ResourceIndexes.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            rows.Add(row);
            return row;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(row).State = EntityState.Detached;
            var winner = await db.ResourceIndexes.FirstOrDefaultAsync(r => r.Id == declared.Id, cancellationToken);
            if (winner is null) throw;
            rows.Add(winner);
            return winner;
        }
    }

    private static ResourceIndex Apply(ResourceIndex row, IndexConfig declared)
    {
        row.UpdateSettings(declared.Name, declared.Priority, declared.CredentialId, declared.Enabled);
        row.UpdateSource(declared.Url, declared.Branch);
        return row;
    }

    private static bool SameUrl(string left, string right) =>
        string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private async Task HandOverRepositoriesAsync(Guid fromIndexId, Guid toIndexId, CancellationToken cancellationToken)
    {
        foreach (var repo in await db.PluginRepositories.Where(r => r.OwnerIndexId == fromIndexId).ToListAsync(cancellationToken))
            repo.SetOwnerIndex(toIndexId, repo.OwnerIndexAdopted);
        foreach (var repo in await db.BlueprintRepositories.Where(r => r.OwnerIndexId == fromIndexId).ToListAsync(cancellationToken))
            repo.SetOwnerIndex(toIndexId, repo.OwnerIndexAdopted);
        foreach (var repo in await db.WidgetRepositories.Where(r => r.OwnerIndexId == fromIndexId).ToListAsync(cancellationToken))
            repo.SetOwnerIndex(toIndexId, repo.OwnerIndexAdopted);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task DisableRepositoriesAsync(Guid indexId, CancellationToken cancellationToken)
    {
        foreach (var repo in await db.PluginRepositories.Where(r => r.OwnerIndexId == indexId && r.IsEnabled).ToListAsync(cancellationToken))
            repo.SetEnabled(false);
        foreach (var repo in await db.BlueprintRepositories.Where(r => r.OwnerIndexId == indexId && r.Enabled).ToListAsync(cancellationToken))
            repo.UpdateSettings(null, null, null, null, enabled: false);
        foreach (var repo in await db.WidgetRepositories.Where(r => r.OwnerIndexId == indexId && r.Enabled).ToListAsync(cancellationToken))
            repo.SetEnabled(false);
        await db.SaveChangesAsync(cancellationToken);
    }
}
