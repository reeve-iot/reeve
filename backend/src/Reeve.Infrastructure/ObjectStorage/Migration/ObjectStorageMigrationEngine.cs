using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal enum ObjectStorageMigrationRunOutcome
{
    Completed,
    Postponed,
    OwnershipLost,
}

internal sealed partial class ObjectStorageMigrationEngine
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MigrationStatusCache _statusCache;
    private readonly IObjectStorageBackendCapProvider _capProvider;
    private readonly ILogger<ObjectStorageMigrationEngine> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _admissionHoldTimeout;
    private readonly IMigrationFence _fence;

    public ObjectStorageMigrationEngine(
        IServiceScopeFactory scopeFactory,
        MigrationStatusCache statusCache,
        IObjectStorageBackendCapProvider capProvider,
        IMigrationFence fence,
        ILogger<ObjectStorageMigrationEngine> logger,
        TimeProvider? timeProvider = null,
        IOptions<ObjectStorageGateOptions>? gateOptions = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _statusCache = statusCache ?? throw new ArgumentNullException(nameof(statusCache));
        _capProvider = capProvider ?? throw new ArgumentNullException(nameof(capProvider));
        _fence = fence ?? throw new ArgumentNullException(nameof(fence));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        var sharedWaitTimeout = gateOptions?.Value.SharedWaitTimeout ?? TimeSpan.FromSeconds(10);
        _admissionHoldTimeout = TimeSpan.FromTicks(sharedWaitTimeout.Ticks / 2);
    }

    internal Func<Task>? OnBeforeCutoverInvalidateForTests { get; set; }
    internal Func<bool, CancellationToken, Task<bool>>? DrainForTests { get; set; }

    internal int SnapshotBatchSize { get; set; } = 500;

    internal int CopyFlushSize { get; set; } = 100;

    internal int SnapshotDeleteChunkSize { get; set; } = 5000;

    internal TimeSpan BarrierLockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal TimeSpan AbortPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    public async Task<ObjectStorageMigrationRunOutcome> RunAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchStop = new CancellationTokenSource();
        var watch = WatchForAbortAsync(migrationId, aborted, watchStop.Token);
        try
        {
            return await RunInternalAsync(migrationId, owner, aborted.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LogInterruptedByStop(_logger, migrationId);
            throw;
        }
        catch (Exception ex) when (ex is MigrationEndedException || (aborted.IsCancellationRequested && !ct.IsCancellationRequested))
        {
            LogEndedDuringPass(_logger, migrationId);
            return ObjectStorageMigrationRunOutcome.Completed;
        }
        catch (OwnershipLostException)
        {
            LogKindOwnershipLost(_logger, migrationId);
            return ObjectStorageMigrationRunOutcome.OwnershipLost;
        }
        catch (CommitOutcomeUnknownException)
        {
            _logger.LogWarning("Migration {MigrationId}: a commit's outcome is unknown; the retry re-reads the row.", migrationId);
            return ObjectStorageMigrationRunOutcome.Postponed;
        }
        catch (ClusterConfigurationException ex)
        {
            _logger.LogError(ex, "Migration {MigrationId} cannot write: the cluster configuration refuses fenced transactions.", migrationId);
            return ObjectStorageMigrationRunOutcome.Completed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration {MigrationId} failed with unhandled exception.", migrationId);
            await MarkFailedAsync(migrationId, owner, ex.Message, ct).ConfigureAwait(false);
            return ObjectStorageMigrationRunOutcome.Completed;
        }
        finally
        {
            await watchStop.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    private async Task WatchForAbortAsync(Guid migrationId, CancellationTokenSource aborted, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(AbortPollInterval, _timeProvider, stop).ConfigureAwait(false);
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                if (await db.ObjectStorageMigrations.AnyAsync(
                        m => m.Id == migrationId && m.Status == ObjectStorageMigrationStatus.Failed, stop).ConfigureAwait(false))
                {
                    await aborted.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Migration {MigrationId}: reading the row to watch for an abort failed; the next poll retries.", migrationId);
            }
        }
    }

    private async Task<ObjectStorageMigrationRunOutcome> RunInternalAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        var migration = await LoadAsync(migrationId, ct).ConfigureAwait(false);
        if (migration is null)
        {
            _logger.LogWarning("Migration {MigrationId} no longer exists; skipping.", migrationId);
            return ObjectStorageMigrationRunOutcome.Completed;
        }

        if (ObjectStorageMigrationStatus.IsTerminal(migration.Status))
        {
            LogAlreadyTerminal(_logger, migrationId, migration.Status);
            return ObjectStorageMigrationRunOutcome.Completed;
        }

        LogResuming(_logger, migrationId, migration.SourceBackend, migration.TargetBackend, migration.Status);

        using (var scope = _scopeFactory.CreateScope())
        {
            InvalidateBackendCaps(scope.ServiceProvider);
        }

        var enteredSnapshot = await EnterSnapshotAsync(migration, migrationId, owner, ct).ConfigureAwait(false);
        if (enteredSnapshot is not null)
        {
            return enteredSnapshot.Value;
        }

        var stagesOutcome = await RunSnapshotCopyVerifyAsync(migration, migrationId, owner, ct).ConfigureAwait(false);
        if (stagesOutcome is not null)
        {
            return stagesOutcome.Value;
        }

        if (migration.Status is not (
                ObjectStorageMigrationStatus.Cutover
                or ObjectStorageMigrationStatus.Verifying
                or ObjectStorageMigrationStatus.Copying
                or ObjectStorageMigrationStatus.ResnapshotInProgress
                or ObjectStorageMigrationStatus.Snapshotting
                or ObjectStorageMigrationStatus.Pending))
        {
            _logger.LogWarning(
                "Migration {MigrationId} has unrecognised non-terminal status {Status}; refusing to cut over without a fresh snapshot+copy+verify.",
                migrationId, migration.Status);
            return ObjectStorageMigrationRunOutcome.Completed;
        }

        return await CutoverAsync(migrationId, owner, ct).ConfigureAwait(false);
    }

    private async Task<ObjectStorageMigrationRunOutcome?> EnterSnapshotAsync(ObjectStorageMigrationEntity migration, Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        if (migration.Status == ObjectStorageMigrationStatus.Pending)
        {
            var claim = await TryClaimPendingAsync(migrationId, owner, ct).ConfigureAwait(false);
            if (claim == ClaimOutcome.Postponed)
            {
                return ObjectStorageMigrationRunOutcome.Postponed;
            }

            if (claim == ClaimOutcome.Lost)
            {
                LogClaimedByAnotherRunner(_logger, migrationId);
                return ObjectStorageMigrationRunOutcome.Completed;
            }

            migration.Status = ObjectStorageMigrationStatus.Snapshotting;
        }

        if (migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress)
        {
            if (!await TryRelatchResnapshottingAsync(migrationId, owner, ct).ConfigureAwait(false))
            {
                LogResnapshotLatchLost(_logger, migrationId);
                return ObjectStorageMigrationRunOutcome.Completed;
            }

            migration.Status = ObjectStorageMigrationStatus.Snapshotting;
        }

        if (migration.Status == ObjectStorageMigrationStatus.Snapshotting)
        {
            if (!await TryReenterSnapshottingAsync(migrationId, owner, ct).ConfigureAwait(false))
            {
                LogSnapshotReentryLost(_logger, migrationId);
                return ObjectStorageMigrationRunOutcome.Completed;
            }

            migration.Status = ObjectStorageMigrationStatus.ResnapshotInProgress;
        }

        return null;
    }

    private async Task<ObjectStorageMigrationRunOutcome?> RunSnapshotCopyVerifyAsync(ObjectStorageMigrationEntity migration, Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        if (migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress)
        {
            await SnapshotAsync(migrationId, owner, ct).ConfigureAwait(false);
            if (!await ValidateCapFitAsync(migrationId, owner, ct).ConfigureAwait(false))
            {
                return ObjectStorageMigrationRunOutcome.Completed;
            }

            await SetStatusAsync(migrationId, ObjectStorageMigrationStatus.Copying, owner, ct).ConfigureAwait(false);
            migration.Status = ObjectStorageMigrationStatus.Copying;
        }

        if (migration.Status is ObjectStorageMigrationStatus.Copying)
        {
            await CopyAsync(migrationId, owner, ct).ConfigureAwait(false);
            await SetStatusAsync(migrationId, ObjectStorageMigrationStatus.Verifying, owner, ct).ConfigureAwait(false);
            migration.Status = ObjectStorageMigrationStatus.Verifying;
        }

        if (migration.Status is ObjectStorageMigrationStatus.Verifying)
        {
            await VerifyAsync(migrationId, ct).ConfigureAwait(false);
            await SetStatusAsync(migrationId, ObjectStorageMigrationStatus.Cutover, owner, ct).ConfigureAwait(false);
            migration.Status = ObjectStorageMigrationStatus.Cutover;
        }

        return null;
    }

    private async Task<ObjectStorageMigrationEntity?> LoadAsync(Guid migrationId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.ObjectStorageMigrations
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == migrationId, ct)
            .ConfigureAwait(false);
    }

    private async Task SnapshotAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        string sourceBackend;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            sourceBackend = (await db.ObjectStorageMigrations
                .AsNoTracking()
                .Where(m => m.Id == migrationId)
                .Select(m => m.SourceBackend)
                .FirstAsync(ct).ConfigureAwait(false));
        }

        var rows = new List<(string Ns, string Key, long Size, bool Sensitive)>();
        using (var scope = _scopeFactory.CreateScope())
        {
            var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();
            var source = resolver.ResolveByName(sourceBackend)
                ?? throw new InvalidOperationException($"Source backend '{sourceBackend}' is not registered.");

            await foreach (var (ns, key, size, sensitive) in source.EnumerateAsync(ct: ct).ConfigureAwait(false))
            {
                rows.Add((ns, key, size, sensitive));
            }
        }

        int deleted;
        do
        {
            deleted = await WriteFencedAsync(owner, db => db.Database.ExecuteSqlAsync(
                $"""
                DELETE FROM core.object_storage_migration_objects
                 WHERE ctid IN (SELECT ctid FROM core.object_storage_migration_objects
                                 WHERE migration_id = {migrationId} LIMIT {SnapshotDeleteChunkSize})
                """, ct), ct).ConfigureAwait(false);
        }
        while (deleted >= SnapshotDeleteChunkSize);

        long total = 0;
        foreach (var batch in rows.Chunk(SnapshotBatchSize))
        {
            await WriteFencedAsync(owner, db =>
            {
                foreach (var (ns, key, size, sensitive) in batch)
                {
                    db.ObjectStorageMigrationObjects.Add(new ObjectStorageMigrationObjectEntity
                    {
                        MigrationId = migrationId,
                        Namespace = ns,
                        Key = key,
                        Sensitive = sensitive,
                        Size = size,
                        Copied = false,
                    });
                }

                return db.SaveChangesAsync(ct);
            }, ct).ConfigureAwait(false);
            total += batch.Length;
        }

        await WriteFencedAsync(owner, async db => RequireLive(await db.ObjectStorageMigrations.Where(IsLive(migrationId))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.TotalObjects, (long?)total)
                .SetProperty(m => m.CopiedObjects, 0L), ct).ConfigureAwait(false)), ct).ConfigureAwait(false);

        LogSnapshotComplete(_logger, migrationId, total);
    }

    private async Task<bool> ValidateCapFitAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        string targetBackend;
        string sourceBackend;
        long? cap;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var migration = await db.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == migrationId, ct).ConfigureAwait(false);
            targetBackend = migration.TargetBackend;
            sourceBackend = migration.SourceBackend;
            cap = _capProvider.GetMaxObjectSizeBytes(targetBackend);
            var catalog = scope.ServiceProvider.GetService<ObjectStorageProviderCatalog>();
            if (catalog?.Find(sourceBackend) is { } sourceDefinition
                && catalog.Find(targetBackend) is { } targetDefinition
                && ObjectStorageProviderLocations.Overlap(sourceDefinition, targetDefinition))
            {
                await MarkFailedAsync(migrationId, owner,
                    $"Source '{sourceBackend}' and target '{targetBackend}' share a storage location: " +
                    $"{ObjectStorageProviderLocations.Describe(sourceDefinition)} and {ObjectStorageProviderLocations.Describe(targetDefinition)} overlap.",
                    ct).ConfigureAwait(false);
                return false;
            }

            if (catalog?.Find(sourceBackend) is { } probedSource
                && catalog.Find(targetBackend) is { } probedTarget
                && ObjectStorageIdentityProbe.IsProbeable(probedSource, probedTarget))
            {
                var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();
                var sourceBackendInstance = resolver.ResolveByName(sourceBackend)
                    ?? throw new InvalidOperationException($"Source backend '{sourceBackend}' is not registered.");
                var targetBackendInstance = resolver.ResolveByName(targetBackend)
                    ?? throw new InvalidOperationException($"Target backend '{targetBackend}' is not registered.");
                if (await ObjectStorageIdentityProbe.SharesStorageAsync(targetBackendInstance, sourceBackendInstance, ct).ConfigureAwait(false))
                {
                    await MarkFailedAsync(migrationId, owner,
                        $"{ProviderRefusal.SameStorage.Code()}: {ProviderRefusal.SameStorage.Detail(sourceBackend)}",
                        ct).ConfigureAwait(false);
                    return false;
                }
            }
        }

        if (cap is null)
        {
            await MarkFailedAsync(migrationId, owner,
                $"Target backend '{targetBackend}' has no definition on this replica.", ct).ConfigureAwait(false);
            return false;
        }

        (string Ns, string Key, long Size)? offender = null;
        using (var scope = _scopeFactory.CreateScope())
        {
            var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();
            var source = resolver.ResolveByName(sourceBackend)
                ?? throw new InvalidOperationException($"Source backend '{sourceBackend}' is not registered.");

            await foreach (var row in source.EnumerateAsync(ct: ct).ConfigureAwait(false))
            {
                if (row.Size > cap.Value)
                {
                    offender = (row.Namespace, row.Key, row.Size);
                    break;
                }
            }
        }

        if (offender is { } o)
        {
            await MarkFailedAsync(migrationId, owner,
                $"Object ({o.Ns}, {o.Key}) of size {o.Size} bytes exceeds the target backend's cap of {cap.Value} bytes.",
                ct).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    private async Task CopyAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();

        var migration = await db.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == migrationId, ct).ConfigureAwait(false);
        var source = resolver.ResolveByName(migration.SourceBackend)
            ?? throw new InvalidOperationException($"Source backend '{migration.SourceBackend}' is not registered.");
        var target = resolver.ResolveByName(migration.TargetBackend)
            ?? throw new InvalidOperationException($"Target backend '{migration.TargetBackend}' is not registered.");

        var uncopied = await db.ObjectStorageMigrationObjects
            .AsNoTracking()
            .Where(o => o.MigrationId == migrationId && !o.Copied)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var flushed = new List<ObjectStorageMigrationObjectEntity>();
        var written = 0;
        foreach (var row in uncopied)
        {
            ct.ThrowIfCancellationRequested();

            await using var stream = await source.OpenReadAsync(row.Namespace, row.Key, ct).ConfigureAwait(false);
            if (stream is not null)
            {
                long? size = row.Sensitive ? null : row.Size;
                owner.EnsureOwner();
                await target.WriteAsync(row.Namespace, row.Key, stream, size: size, sensitive: row.Sensitive, ct).ConfigureAwait(false);
                written++;
            }

            flushed.Add(row);
            if (flushed.Count >= CopyFlushSize)
            {
                await FlushCopiedAsync(migrationId, owner, flushed, written, ct).ConfigureAwait(false);
                flushed.Clear();
                written = 0;
            }
        }

        if (flushed.Count > 0)
        {
            await FlushCopiedAsync(migrationId, owner, flushed, written, ct).ConfigureAwait(false);
        }

        await RemoveObjectsOutsideSnapshotAsync(db, migrationId, target, owner, ct).ConfigureAwait(false);

        var progress = await db.ObjectStorageMigrations
            .AsNoTracking()
            .Where(m => m.Id == migrationId)
            .Select(m => new { m.CopiedObjects, m.TotalObjects })
            .FirstAsync(ct)
            .ConfigureAwait(false);
        LogCopyStepComplete(_logger, migrationId, progress.CopiedObjects, progress.TotalObjects);
    }

    private async Task RemoveObjectsOutsideSnapshotAsync(
        ReeveDbContext db, Guid migrationId, IObjectStorageBackend target, OwnedContext owner, CancellationToken ct)
    {
        var snapshot = (await db.ObjectStorageMigrationObjects
                .AsNoTracking()
                .Where(o => o.MigrationId == migrationId)
                .Select(o => new { o.Namespace, o.Key })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(o => (o.Namespace, o.Key))
            .ToHashSet();

        var stale = new List<(string Namespace, string Key)>();
        await foreach (var (ns, key, _, _) in target.EnumerateAsync(ct: ct).ConfigureAwait(false))
        {
            if (!snapshot.Contains((ns, key)))
            {
                stale.Add((ns, key));
            }
        }

        foreach (var (ns, key) in stale)
        {
            ct.ThrowIfCancellationRequested();
            owner.EnsureOwner();
            await target.DeleteAsync(ns, key, ct).ConfigureAwait(false);
        }

        if (stale.Count > 0)
        {
            LogStaleTargetObjectsRemoved(_logger, migrationId, stale.Count);
        }
    }

    private Task<int> FlushCopiedAsync(Guid migrationId, OwnedContext owner, List<ObjectStorageMigrationObjectEntity> rows, int written, CancellationToken ct) =>
        WriteFencedAsync(owner, async db =>
        {
            foreach (var row in rows)
            {
                var stub = new ObjectStorageMigrationObjectEntity { MigrationId = migrationId, Namespace = row.Namespace, Key = row.Key };
                db.ObjectStorageMigrationObjects.Attach(stub);
                stub.Copied = true;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return RequireLive(await db.ObjectStorageMigrations.Where(IsLive(migrationId))
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.CopiedObjects, m => m.CopiedObjects + written), ct)
                .ConfigureAwait(false));
        }, ct);

    private static Expression<Func<ObjectStorageMigrationEntity, bool>> IsLive(Guid migrationId) =>
        m => m.Id == migrationId
             && m.Status != ObjectStorageMigrationStatus.Done
             && m.Status != ObjectStorageMigrationStatus.Failed;

    private static int RequireLive(int affected) =>
        affected > 0 ? affected : throw new MigrationEndedException();

    private sealed class MigrationEndedException : Exception;

    private async Task<T> WriteFencedAsync<T>(OwnedContext owner, Func<ReeveDbContext, Task<T>> write, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var tx = await _fence.BeginAsync(owner, db, ct).ConfigureAwait(false);
        var result = await write(db).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private async Task VerifyAsync(Guid migrationId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();

        var migration = await db.ObjectStorageMigrations.FirstAsync(m => m.Id == migrationId, ct).ConfigureAwait(false);
        if (ObjectStorageMigrationStatus.IsTerminal(migration.Status))
        {
            throw new MigrationEndedException();
        }

        var target = resolver.ResolveByName(migration.TargetBackend)
            ?? throw new InvalidOperationException($"Target backend '{migration.TargetBackend}' is not registered.");

        var rows = await db.ObjectStorageMigrationObjects
            .Where(o => o.MigrationId == migrationId)
            .Select(o => new { o.Namespace, o.Key })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var r in rows)
        {
            var meta = await target.GetMetadataAsync(r.Namespace, r.Key, ct).ConfigureAwait(false);
            if (meta is null)
            {
                throw new InvalidOperationException(
                    $"Verify step failed: target backend is missing ({r.Namespace}, {r.Key}).");
            }
        }

        LogVerifyConfirmedParity(_logger, migrationId, rows.Count);
    }

    private async Task<ObjectStorageMigrationRunOutcome> CutoverAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        owner.EnsureOwner();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeSettings = scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>();

        var migration = await db.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == migrationId, ct).ConfigureAwait(false);

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (!await TryDrainAsync(db, withMigrationMutex: false, migrationId, "cutover", ct).ConfigureAwait(false))
        {
            return ObjectStorageMigrationRunOutcome.Postponed;
        }

        var completedUtc = _timeProvider.GetUtcNow();
        var advanced = await db.ObjectStorageMigrations
            .Where(m => m.Id == migrationId && m.Status == ObjectStorageMigrationStatus.Cutover)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Done)
                .SetProperty(m => m.CompletedUtc, (DateTimeOffset?)completedUtc)
                .SetProperty(m => m.Error, (string?)null), ct)
            .ConfigureAwait(false);
        if (advanced == 0)
        {
            LogNotInCutover(_logger, migrationId);
            return ObjectStorageMigrationRunOutcome.Completed;
        }

        await runtimeSettings.SetAsync(
            MigrationStatusCache.RuntimeSettingsCategory,
            MigrationStatusCache.ActiveBackendKey,
            migration.TargetBackend,
            sensitive: false,
            ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        _statusCache.UpdateActiveBackend(migration.TargetBackend);
        _statusCache.UpdateMigrationStatus(migrationId, ObjectStorageMigrationStatus.Done, migration.TargetBackend);

        if (OnBeforeCutoverInvalidateForTests is { } hook)
        {
            await hook().ConfigureAwait(false);
        }

        InvalidateBackendCaps(scope.ServiceProvider);

        LogCutoverCommitted(_logger, migrationId, migration.TargetBackend);
        return ObjectStorageMigrationRunOutcome.Completed;
    }

    private static void InvalidateBackendCaps(IServiceProvider services)
    {
        services.GetService<BackendCapReader>()?.Invalidate();
    }

    private async Task<ClaimOutcome> TryClaimPendingAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        owner.EnsureOwner();
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (!await TryDrainAsync(db, withMigrationMutex: true, migrationId, "claim", ct).ConfigureAwait(false))
        {
            return ClaimOutcome.Postponed;
        }

        var affected = await db.ObjectStorageMigrations
            .Where(m => m.Id == migrationId && m.Status == ObjectStorageMigrationStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, ObjectStorageMigrationStatus.Snapshotting), ct)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            return ClaimOutcome.Lost;
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        _statusCache.UpdateMigrationStatus(migrationId, ObjectStorageMigrationStatus.Snapshotting);
        return ClaimOutcome.Claimed;
    }

    private async Task<bool> TryReenterSnapshottingAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        var affected = await WriteFencedAsync(owner, db => db.ObjectStorageMigrations
            .Where(m => m.Id == migrationId && m.Status == ObjectStorageMigrationStatus.Snapshotting)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, ObjectStorageMigrationStatus.ResnapshotInProgress), ct), ct)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            return false;
        }

        _statusCache.UpdateMigrationStatus(migrationId, ObjectStorageMigrationStatus.ResnapshotInProgress);
        return true;
    }

    private async Task<bool> TryRelatchResnapshottingAsync(Guid migrationId, OwnedContext owner, CancellationToken ct)
    {
        var affected = await WriteFencedAsync(owner, db => db.ObjectStorageMigrations
            .Where(m => m.Id == migrationId && m.Status == ObjectStorageMigrationStatus.ResnapshotInProgress)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, ObjectStorageMigrationStatus.Snapshotting), ct), ct)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            return false;
        }

        _statusCache.UpdateMigrationStatus(migrationId, ObjectStorageMigrationStatus.Snapshotting);
        return true;
    }

    private async Task<bool> TryDrainAsync(ReeveDbContext db, bool withMigrationMutex, Guid migrationId, string step, CancellationToken ct)
    {
        bool acquired;
        TimeSpan waitBound;
        if (DrainForTests is { } drainForTests)
        {
            acquired = await drainForTests(withMigrationMutex, ct).ConfigureAwait(false);
            waitBound = acquired ? TimeSpan.Zero : _admissionHoldTimeout;
        }
        else
        {
            var attempt = await ObjectStorageAuthority.TryDrainDetailedAsync(
                db, BarrierLockTimeout, withMigrationMutex, ct, _admissionHoldTimeout).ConfigureAwait(false);
            acquired = attempt.Acquired;
            waitBound = attempt.WaitBound;
        }

        if (acquired)
        {
            return true;
        }

        _logger.LogWarning(
            "Migration {MigrationId} {Step} postponed: the storage drain reached its {WaitBound} wait bound.",
            migrationId, step, waitBound);
        return false;
    }

    private enum ClaimOutcome
    {
        Claimed,
        Postponed,
        Lost,
    }

    private async Task SetStatusAsync(Guid migrationId, string newStatus, OwnedContext owner, CancellationToken ct)
    {
        await WriteFencedAsync(owner, async db => RequireLive(await db.ObjectStorageMigrations.Where(IsLive(migrationId))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, newStatus), ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
        _statusCache.UpdateMigrationStatus(migrationId, newStatus);
    }

    private async Task MarkFailedAsync(Guid migrationId, OwnedContext owner, string error, CancellationToken ct)
    {
        try
        {
            var completedUtc = _timeProvider.GetUtcNow();
            var marked = await WriteFencedAsync(owner, db => db.ObjectStorageMigrations.Where(IsLive(migrationId))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Failed)
                    .SetProperty(m => m.Error, error)
                    .SetProperty(m => m.CompletedUtc, (DateTimeOffset?)completedUtc), ct), ct).ConfigureAwait(false);
            if (marked > 0)
            {
                _statusCache.UpdateMigrationStatus(migrationId, ObjectStorageMigrationStatus.Failed);
                _logger.LogWarning("Migration {MigrationId} marked failed: {Error}", migrationId, error);
            }
        }
        catch (Exception ex) when (ex is OwnershipLostException or CommitOutcomeUnknownException)
        {
            LogFailureNotRecorded(_logger, ex, migrationId, error);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record migration {MigrationId} failure ({Error}); state inconsistent.", migrationId, error);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} interrupted by a stop; the next owner resumes it.")]
    private static partial void LogInterruptedByStop(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} was ended while this pass ran (an operator aborted it); the pass stops without writing.")]
    private static partial void LogEndedDuringPass(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId}: this replica no longer owns the kind; the pass ends and the next owner resumes it.")]
    private static partial void LogKindOwnershipLost(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} already terminal ({Status}); skipping.")]
    private static partial void LogAlreadyTerminal(ILogger logger, Guid migrationId, string status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resuming migration {MigrationId} ({Source} → {Target}) at status {Status}.")]
    private static partial void LogResuming(ILogger logger, Guid migrationId, string source, string target, string status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} already claimed by another runner (pending → snapshotting CAS lost); skipping.")]
    private static partial void LogClaimedByAnotherRunner(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} resnapshotting re-latch CAS lost to another runner; skipping.")]
    private static partial void LogResnapshotLatchLost(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} snapshotting re-entry CAS lost to another runner; skipping.")]
    private static partial void LogSnapshotReentryLost(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} snapshot complete: {Total} objects.")]
    private static partial void LogSnapshotComplete(ILogger logger, Guid migrationId, long total);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} copy step complete: {Copied}/{Total}.")]
    private static partial void LogCopyStepComplete(ILogger logger, Guid migrationId, long copied, long? total);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} removed {Count} objects from the target that the source no longer holds.")]
    private static partial void LogStaleTargetObjectsRemoved(ILogger logger, Guid migrationId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} verify step confirmed parity for {Count} objects.")]
    private static partial void LogVerifyConfirmedParity(ILogger logger, Guid migrationId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} is no longer in cutover; another runner moved it on, so this cutover changes nothing.")]
    private static partial void LogNotInCutover(ILogger logger, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} cutover committed; active backend is now '{Backend}'.")]
    private static partial void LogCutoverCommitted(ILogger logger, Guid migrationId, string backend);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migration {MigrationId} failure ({Error}) not recorded: the tenure ended or the commit is unknown; the next owner re-reads the row.")]
    private static partial void LogFailureNotRecorded(ILogger logger, Exception exception, Guid migrationId, string error);
}
