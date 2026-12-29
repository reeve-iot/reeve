using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Repositories.Sync;

internal sealed class CatalogueMemory
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(5);

    private readonly Dictionary<RepositorySyncTarget, FailedSyncs> failures = [];

    private IReadOnlyList<IndexConfig>? syncedIndexes;

    public bool IsDue(CatalogueRow row, DateTimeOffset now) => DueAt(row) is not { } due || now >= due;

    public DateTimeOffset? DueAt(CatalogueRow row) => LastAttempt(row) + DelayAfter(FailuresInARow(row));

    public void RecordFailure(CatalogueRow row, DateTimeOffset now) =>
        failures[row.Target] = new FailedSyncs(FailuresInARow(row) + 1, now);

    public void RecordSuccess(CatalogueRow row) => failures.Remove(row.Target);

    public void KeepOnly(IEnumerable<CatalogueRow> rows)
    {
        var kept = rows.Select(row => row.Target).ToHashSet();
        foreach (var removed in failures.Keys.Where(target => !kept.Contains(target)).ToList())
            failures.Remove(removed);
    }

    public bool DiffersFromSynced(IndexesConfig indexes) =>
        syncedIndexes is null
        || syncedIndexes.Count != indexes.Indexes.Count
        || !syncedIndexes.Zip(indexes.Indexes, IsSame).All(same => same);

    public void RememberSynced(IndexesConfig indexes) => syncedIndexes = indexes.Indexes;

    private int FailuresInARow(CatalogueRow row)
    {
        var known = failures.TryGetValue(row.Target, out var failed) ? failed : (FailedSyncs?)null;
        var syncedSince = row.LastSyncError is null && (known is null || row.LastSyncedAtUtc > known.Value.LastAtUtc);
        return syncedSince ? 0 : known?.InARow ?? 1;
    }

    private DateTimeOffset? LastAttempt(CatalogueRow row) =>
        failures.TryGetValue(row.Target, out var failed) && !(row.LastSyncedAtUtc > failed.LastAtUtc)
            ? failed.LastAtUtc
            : row.LastSyncedAtUtc;

    private static TimeSpan DelayAfter(int failuresInARow) =>
        failuresInARow == 0
            ? Interval
            : TimeSpan.FromMinutes(Math.Min(FirstRetry.TotalMinutes * Math.Pow(2, failuresInARow - 1), Interval.TotalMinutes));

    private static bool IsSame(IndexConfig left, IndexConfig right) =>
        left with { Token = null } == right with { Token = null } && left.Token?.Value == right.Token?.Value;

    private readonly record struct FailedSyncs(int InARow, DateTimeOffset LastAtUtc);
}
