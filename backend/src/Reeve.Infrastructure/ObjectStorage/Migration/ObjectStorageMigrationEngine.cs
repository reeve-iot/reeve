using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed partial class ObjectStorageMigrationEngine(
    IServiceScopeFactory scopeFactory,
    ObjectStorageStateCache states,
    ObjectStorageStateFollower follower,
    ObjectStorageProviderCatalog catalog,
    IObjectStorageBackendCapProvider caps,
    IBackendReplicas replicas,
    IReplicaRequests requests,
    TimeProvider time,
    ILogger<ObjectStorageMigrationEngine> logger)
{
    internal const int ProgressInterval = 100;

    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan WritesInFlight = TimeSpan.FromSeconds(30);

    public async Task RunAsync(Guid switchId, CancellationToken stop)
    {
        var run = new SwitchRun(switchId, Guid.NewGuid());
        if (!await ClaimAsync(run, stop).ConfigureAwait(false))
        {
            LogEnded(logger, switchId);
            await follower.AnnounceAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            await RunCoreAsync(run, stop).ConfigureAwait(false);
        }
        catch (SwitchEndedException)
        {
            LogEnded(logger, switchId);
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            LogInterruptedByStop(logger, switchId);
            stop.ThrowIfCancellationRequested();
        }
        catch (Exception exception)
        {
            LogFailed(logger, exception, switchId);
            await MarkFailedAsync(run, exception.Message).ConfigureAwait(false);
        }

        await follower.AnnounceAsync().ConfigureAwait(false);
    }

    private async Task RunCoreAsync(SwitchRun run, CancellationToken stop)
    {
        var switchId = run.SwitchId;
        await states.ReloadAsync(stop).ConfigureAwait(false);

        await using var scope = scopeFactory.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
            .AsNoTracking()
            .FirstAsync(m => m.Id == switchId, stop)
            .ConfigureAwait(false);
        LogStarted(logger, switchId, row.SourceBackend, row.TargetBackend);

        await PrepareReplicasAsync(switchId, row.TargetBackend, stop).ConfigureAwait(false);
        await Task.Delay(WritesInFlight, time, stop).ConfigureAwait(false);

        var cap = caps.GetMaxObjectSizeBytes(row.TargetBackend)
            ?? throw new InvalidOperationException($"Target backend '{row.TargetBackend}' has no definition on this replica.");
        var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();
        var source = resolver.ResolveByName(row.SourceBackend)
            ?? throw new InvalidOperationException($"Source backend '{row.SourceBackend}' is not registered.");
        var target = resolver.ResolveByName(row.TargetBackend)
            ?? throw new InvalidOperationException($"Target backend '{row.TargetBackend}' is not registered.");

        await RefuseSharedStorageAsync(row.SourceBackend, source, row.TargetBackend, target, stop).ConfigureAwait(false);
        await CopyAsync(run, source, target, cap, stop).ConfigureAwait(false);
        await CompareAsync(switchId, source, target, stop).ConfigureAwait(false);
        await CutOverAsync(run, row.TargetBackend, stop).ConfigureAwait(false);
        LogDone(logger, switchId, row.TargetBackend);
    }

    private async Task PrepareReplicasAsync(Guid switchId, string target, CancellationToken stop)
    {
        var folder = catalog.Find(target) is { Kind: ObjectStorageProviderKind.Filesystem } definition ? definition.RootPath : null;
        var markerName = folder is null ? null : $".storage-switch-{switchId:N}";
        var marker = folder is null ? null : Path.Combine(folder, markerName!);
        try
        {
            if (marker is not null)
            {
                await WriteMarkerAsync(marker, folder!, stop).ConfigureAwait(false);
            }

            var request = new PrepareStorageSwitch(switchId, folder, markerName);
            var problems = await Task.WhenAll(replicas.Active
                    .Select(replica => replica.ReplicaId)
                    .Append(replicas.Self.ReplicaId)
                    .Distinct(StringComparer.Ordinal)
                    .Select(replicaId => PrepareReplicaAsync(replicaId, request, stop)))
                .ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            if (problems.OfType<string>().ToList() is { Count: > 0 } found)
            {
                throw new InvalidOperationException(string.Join(" ", found) + " Correct this and start the switch again.");
            }
        }
        finally
        {
            RemoveMarker(marker);
        }
    }

    private async Task<string?> PrepareReplicaAsync(string replicaId, PrepareStorageSwitch request, CancellationToken stop)
    {
        var answer = await requests
            .AskAsync<PrepareStorageSwitch, StorageSwitchReadiness>(replicaId, request, AnswerTimeout, stop)
            .ConfigureAwait(false);
        return answer switch
        {
            ReplicaAnswer<StorageSwitchReadiness>.Answered { Value: StorageSwitchReadiness.Ready } => null,
            ReplicaAnswer<StorageSwitchReadiness>.Answered { Value: StorageSwitchReadiness.CannotRead refusal } =>
                $"Replica '{replicaId}' cannot take part in the switch: {refusal.Reason}.",
            ReplicaAnswer<StorageSwitchReadiness>.Gone =>
                $"Replica '{replicaId}' stopped while the switch was being prepared.",
            _ => $"Replica '{replicaId}' did not answer within {AnswerTimeout.TotalSeconds:0} seconds.",
        };
    }

    private async Task WriteMarkerAsync(string marker, string folder, CancellationToken stop)
    {
        try
        {
            await File.WriteAllTextAsync(marker, replicas.Self.ReplicaId, stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Replica '{replicas.Self.ReplicaId}' cannot write to the folder '{folder}': {exception.Message}", exception);
        }
    }

    private void RemoveMarker(string? marker)
    {
        if (marker is null)
        {
            return;
        }

        try
        {
            File.Delete(marker);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogMarkerNotRemoved(logger, exception, marker);
        }
    }

    private async Task RefuseSharedStorageAsync(
        string sourceName, IObjectStorageBackend source, string targetName, IObjectStorageBackend target, CancellationToken stop)
    {
        if (catalog.Find(sourceName) is not { } sourceDefinition || catalog.Find(targetName) is not { } targetDefinition)
        {
            return;
        }

        if (ObjectStorageProviderLocations.Overlap(sourceDefinition, targetDefinition))
        {
            throw new InvalidOperationException(
                $"Source '{sourceName}' and target '{targetName}' share a storage location: " +
                $"{ObjectStorageProviderLocations.Describe(sourceDefinition)} and {ObjectStorageProviderLocations.Describe(targetDefinition)} overlap.");
        }

        if (ObjectStorageIdentityProbe.IsProbeable(sourceDefinition, targetDefinition)
            && await ObjectStorageIdentityProbe.SharesStorageAsync(target, source, stop).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"{ProviderRefusal.SameStorage.Code()}: {ProviderRefusal.SameStorage.Detail(sourceName)}");
        }
    }

    private async Task CopyAsync(
        SwitchRun run, IObjectStorageBackend source, IObjectStorageBackend target, long cap, CancellationToken stop)
    {
        var objects = await ListAsync(source, stop).ConfigureAwait(false);
        foreach (var ((ns, key), (size, _)) in objects)
        {
            if (size > cap)
            {
                throw new InvalidOperationException(
                    $"Object ({ns}, {key}) of size {size} bytes exceeds the target backend's cap of {cap} bytes.");
            }
        }

        long copied = 0;
        await SaveProgressAsync(run, copied, objects.Count, stop).ConfigureAwait(false);
        foreach (var ((ns, key), (size, sensitive)) in objects)
        {
            stop.ThrowIfCancellationRequested();
            await using (var content = await source.OpenReadAsync(ns, key, stop).ConfigureAwait(false))
            {
                if (content is not null)
                {
                    await target.WriteAsync(ns, key, content, sensitive ? null : size, sensitive, stop).ConfigureAwait(false);
                }
            }

            copied++;
            if (copied % ProgressInterval == 0 || copied == objects.Count)
            {
                await SaveProgressAsync(run, copied, objects.Count, stop).ConfigureAwait(false);
            }
        }
    }

    private async Task CompareAsync(
        Guid switchId, IObjectStorageBackend source, IObjectStorageBackend target, CancellationToken stop)
    {
        var expected = await ListAsync(source, stop).ConfigureAwait(false);
        var found = await ListAsync(target, stop).ConfigureAwait(false);
        foreach (var (name, (size, sensitive)) in expected)
        {
            if (!found.TryGetValue(name, out var copy))
            {
                throw new InvalidOperationException($"Object ({name.Namespace}, {name.Key}) is missing in the target after the copy.");
            }

            if (!sensitive && copy.Size != size)
            {
                throw new InvalidOperationException(
                    $"Object ({name.Namespace}, {name.Key}) has {size} bytes in the source and {copy.Size} bytes in the target after the copy.");
            }
        }

        var surplus = found.Keys.Where(name => !expected.ContainsKey(name)).ToList();
        foreach (var (ns, key) in surplus)
        {
            await target.DeleteAsync(ns, key, stop).ConfigureAwait(false);
        }

        LogCompared(logger, switchId, expected.Count, surplus.Count);
    }

    private async Task CutOverAsync(SwitchRun run, string target, CancellationToken stop)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(stop).ConfigureAwait(false);
        await db.Database.AdvisoryXactLockAsync(ObjectStorageAuthority.MigrationMutex, cancellationToken: stop).ConfigureAwait(false);

        var completed = time.GetUtcNow();
        var advanced = await db.ObjectStorageMigrations
            .Where(m => m.Id == run.SwitchId && m.RunId == run.RunId && m.Status == ObjectStorageMigrationStatus.Copying)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Done)
                .SetProperty(m => m.CompletedUtc, (DateTimeOffset?)completed)
                .SetProperty(m => m.Error, (string?)null), stop)
            .ConfigureAwait(false);
        if (advanced == 0)
        {
            throw new SwitchEndedException();
        }

        await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>().SetAsync(
            ObjectStorageStateCache.RuntimeSettingsCategory,
            ObjectStorageStateCache.ActiveBackendKey,
            target,
            sensitive: false,
            stop).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SaveProgressAsync(SwitchRun run, long copied, long total, CancellationToken stop)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var saved = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
            .Where(m => m.Id == run.SwitchId && m.RunId == run.RunId && m.Status == ObjectStorageMigrationStatus.Copying)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.TotalObjects, (long?)total)
                .SetProperty(m => m.CopiedObjects, copied), stop)
            .ConfigureAwait(false);
        if (saved == 0)
        {
            throw new SwitchEndedException();
        }
    }

    private async Task<bool> ClaimAsync(SwitchRun run, CancellationToken stop)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
            .Where(m => m.Id == run.SwitchId
                && (m.Status == ObjectStorageMigrationStatus.Pending || m.Status == ObjectStorageMigrationStatus.Copying))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Copying)
                .SetProperty(m => m.RunId, (Guid?)run.RunId), stop)
            .ConfigureAwait(false) > 0;
    }

    private async Task MarkFailedAsync(SwitchRun run, string error)
    {
        var completed = time.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
            .Where(m => m.Id == run.SwitchId && m.RunId == run.RunId && m.Status == ObjectStorageMigrationStatus.Copying)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Failed)
                .SetProperty(m => m.Error, error)
                .SetProperty(m => m.CompletedUtc, (DateTimeOffset?)completed), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private readonly record struct SwitchRun(Guid SwitchId, Guid RunId);

    private static async Task<Dictionary<(string Namespace, string Key), (long Size, bool Sensitive)>> ListAsync(
        IObjectStorageBackend backend, CancellationToken ct)
    {
        var objects = new Dictionary<(string Namespace, string Key), (long Size, bool Sensitive)>();
        await foreach (var (ns, key, size, sensitive) in backend.EnumerateAsync(ct: ct).ConfigureAwait(false))
        {
            objects[(ns, key)] = (size, sensitive);
        }

        return objects;
    }

    private sealed class SwitchEndedException : Exception;

    [LoggerMessage(Level = LogLevel.Information, Message = "Object-storage switch {SwitchId}: {Source} -> {Target} starts copying.")]
    private static partial void LogStarted(ILogger logger, Guid switchId, string source, string target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Object-storage switch {SwitchId}: the target holds all {Count} objects; {Surplus} others were deleted from it.")]
    private static partial void LogCompared(ILogger logger, Guid switchId, int count, int surplus);

    [LoggerMessage(Level = LogLevel.Information, Message = "Object-storage switch {SwitchId} is done; the active backend is '{Backend}'.")]
    private static partial void LogDone(ILogger logger, Guid switchId, string backend);

    [LoggerMessage(Level = LogLevel.Information, Message = "Object-storage switch {SwitchId} has already ended; this run stops.")]
    private static partial void LogEnded(ILogger logger, Guid switchId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Object-storage switch {SwitchId} was interrupted because this replica stops; the next run copies from the start.")]
    private static partial void LogInterruptedByStop(ILogger logger, Guid switchId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Object-storage switch {SwitchId} failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid switchId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The file '{Marker}' that a storage switch wrote could not be removed; delete it by hand.")]
    private static partial void LogMarkerNotRemoved(ILogger logger, Exception exception, string marker);
}
