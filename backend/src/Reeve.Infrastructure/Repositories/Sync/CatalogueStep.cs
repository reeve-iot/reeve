using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Repositories.Sync;

internal sealed class CatalogueStep(
    ReeveDbContext db,
    IFeatureConfig<IndexesConfig> indexesConfig,
    ManagedIndexRows managedRows,
    IPluginSystemUserResolver systemUser,
    IRepositorySyncs repositorySyncs,
    CatalogueMemory memory,
    TimeProvider time,
    ILogger<CatalogueStep> logger) : IMaintenanceStep
{
    public const string Name = "catalogue";

    private static readonly TimeSpan SoonestNext = TimeSpan.FromMinutes(1);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var declared = indexesConfig.TryGet() ?? new IndexesConfig([]);
        if (indexesConfig.IsManaged)
        {
            await managedRows.EnsureAsync(await systemUser.GetSystemUserIdAsync(stop), stop);
            db.ChangeTracker.Clear();
        }

        var indexes = await ReadIndexesAsync(declared, stop);
        var indexesChanged = indexesConfig.IsManaged && memory.DiffersFromSynced(declared);
        var indexRuns = await SyncAsync(indexesChanged ? indexes : Due(indexes), stop);
        memory.RememberSynced(declared);

        var syncedIndexes = indexRuns.Where(run => !run.Failed).Select(run => run.Row.Id).ToHashSet();
        var repositories = await ReadRepositoriesAsync(stop);
        memory.KeepOnly(indexes.Concat(repositories));
        var repositoryRuns = await SyncAsync(
            Due(repositories.Where(row => row.OwnerIndexId is not { } owner || !syncedIndexes.Contains(owner))), stop);

        return new StepOutcome.Done(Describe([.. indexRuns, .. repositoryRuns]), await NextIn(declared, stop));
    }

    private async Task<TimeSpan?> NextIn(IndexesConfig declared, CancellationToken stop)
    {
        List<CatalogueRow> rows = [.. await ReadIndexesAsync(declared, stop), .. await ReadRepositoriesAsync(stop)];
        if (rows.Count == 0) return null;

        var now = time.GetUtcNow();
        var next = rows.Min(row => memory.DueAt(row) ?? now) - now;
        return next > SoonestNext ? next : SoonestNext;
    }

    private List<CatalogueRow> Due(IEnumerable<CatalogueRow> rows)
    {
        var now = time.GetUtcNow();
        return rows.Where(row => memory.IsDue(row, now)).ToList();
    }

    private async Task<List<CatalogueRun>> SyncAsync(IReadOnlyList<CatalogueRow> rows, CancellationToken stop)
    {
        var runs = new List<CatalogueRun>();
        foreach (var row in rows)
        {
            if (await FailsAsync(row, stop) is not { } failed) continue;

            runs.Add(new CatalogueRun(row, failed));
            if (failed) memory.RecordFailure(row, time.GetUtcNow());
            else memory.RecordSuccess(row);
        }

        return runs;
    }

    private async Task<bool?> FailsAsync(CatalogueRow row, CancellationToken stop)
    {
        try
        {
            return await repositorySyncs.SyncAsync(row.Kind, row.Id, actorUserId: null, RepositorySyncTrigger.Scheduled, stop) switch
            {
                RepositorySyncResult.NotFound => null,
                RepositorySyncResult.Synced => await Rows(row.Kind).AnyAsync(r => r.Id == row.Id && r.LastSyncError != null, stop),
                _ => true,
            };
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The periodic sync of the {Kind} repository {RepositoryId} did not end.", row.Kind, row.Id);
            return true;
        }
    }

    private async Task<List<CatalogueRow>> ReadIndexesAsync(IndexesConfig declared, CancellationToken stop)
    {
        var rows = await Rows(RepositorySyncKind.Index).ToDictionaryAsync(row => row.Id, stop);
        return declared.EnabledByPriority()
            .Select(index => rows.GetValueOrDefault(index.Id) ?? new CatalogueRow { Kind = RepositorySyncKind.Index, Id = index.Id })
            .ToList();
    }

    private async Task<List<CatalogueRow>> ReadRepositoriesAsync(CancellationToken stop) =>
    [
        .. await Rows(RepositorySyncKind.Plugin).ToListAsync(stop),
        .. await Rows(RepositorySyncKind.Blueprint).ToListAsync(stop),
        .. await Rows(RepositorySyncKind.Widget).ToListAsync(stop),
    ];

    private IQueryable<CatalogueRow> Rows(RepositorySyncKind kind) => kind switch
    {
        RepositorySyncKind.Plugin => db.PluginRepositories.AsNoTracking().Where(r => r.IsEnabled).Select(r => new CatalogueRow
        {
            Kind = RepositorySyncKind.Plugin,
            Id = r.Id,
            OwnerIndexId = r.OwnerIndexId,
            LastSyncedAtUtc = r.LastSyncedAtUtc,
            LastSyncError = r.LastSyncError,
        }),
        RepositorySyncKind.Blueprint => db.BlueprintRepositories.AsNoTracking().Where(r => r.Enabled).Select(r => new CatalogueRow
        {
            Kind = RepositorySyncKind.Blueprint,
            Id = r.Id,
            OwnerIndexId = r.OwnerIndexId,
            LastSyncedAtUtc = r.LastFetchedUtc,
            LastSyncError = r.LastSyncError,
        }),
        RepositorySyncKind.Widget => db.WidgetRepositories.AsNoTracking().Where(r => r.Enabled).Select(r => new CatalogueRow
        {
            Kind = RepositorySyncKind.Widget,
            Id = r.Id,
            OwnerIndexId = r.OwnerIndexId,
            LastSyncedAtUtc = r.LastFetchedUtc,
            LastSyncError = r.LastSyncError,
        }),
        RepositorySyncKind.Index => db.ResourceIndexes.AsNoTracking().Select(r => new CatalogueRow
        {
            Kind = RepositorySyncKind.Index,
            Id = r.Id,
            LastSyncedAtUtc = r.LastSyncedAtUtc,
            LastSyncError = r.LastSyncError,
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static string? Describe(IReadOnlyCollection<CatalogueRun> runs)
    {
        if (runs.Count == 0) return null;
        var repositories = runs.Count == 1 ? "repository" : "repositories";
        var failed = runs.Count(run => run.Failed);
        return failed == 0 ? $"{runs.Count} {repositories} synced" : $"{failed} of {runs.Count} {repositories} failed";
    }

    private sealed record CatalogueRun(CatalogueRow Row, bool Failed);
}
