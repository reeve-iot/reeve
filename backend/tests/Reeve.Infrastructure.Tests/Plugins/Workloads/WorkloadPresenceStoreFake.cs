using System.Collections.Concurrent;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadPresenceStoreFake : IWorkloadPresenceStore
{
    private readonly ConcurrentDictionary<Guid, WorkloadPresenceEntry> _entries = new();

    public bool FaultReads { get; set; }

    public void Drop(Guid instanceId) => _entries.TryRemove(instanceId, out _);

    public int TryGetCount { get; private set; }
    public Func<Task>? BeforeUpsert { get; set; }
    public Func<Task>? BeforeRemoveIfSession { get; set; }
    public bool FaultRemovals { get; set; }

    public void SeedMatching(Guid instanceId, string specHash)
    {
        var now = DateTimeOffset.UtcNow;
        _entries[instanceId] = new WorkloadPresenceEntry(
            instanceId,
            ReplicaId: "replica-test",
            SessionId: Guid.NewGuid(),
            SpecHash: specHash,
            AppVersion: "1.0.0",
            ApiSchema: null,
            ProtocolVersion: "1",
            ProtocolMinSupported: "1",
            ConnectedAtUtc: now,
            LastHeartbeatUtc: now,
            HeartbeatSeconds: 30);
    }

    public void SeedWithAppVersion(Guid instanceId, string specHash, string appVersion, string replicaId = "replica-test")
    {
        var now = DateTimeOffset.UtcNow;
        _entries[instanceId] = new WorkloadPresenceEntry(
            instanceId,
            ReplicaId: replicaId,
            SessionId: Guid.NewGuid(),
            SpecHash: specHash,
            AppVersion: appVersion,
            ApiSchema: null,
            ProtocolVersion: "1",
            ProtocolMinSupported: "1",
            ConnectedAtUtc: now,
            LastHeartbeatUtc: now,
            HeartbeatSeconds: 30);
    }

    public async ValueTask UpsertAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
    {
        if (BeforeUpsert is { } hook)
        {
            BeforeUpsert = null;
            await hook();
        }
        if (FaultReads || FaultUpserts)
        {
            throw new InvalidOperationException("presence store fault (test).");
        }

        _entries[entry.InstanceId] = entry;
    }

    public ValueTask<WorkloadPresenceEntry?> TryGetAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        TryGetCount++;
        if (FaultReads)
        {
            throw new InvalidOperationException("presence store fault (test).");
        }

        return ValueTask.FromResult(_entries.TryGetValue(instanceId, out var e) ? e : null);
    }

    public Func<Task>? OnUpsertIfSessionAfterRead { get; set; }

    public async ValueTask<bool> UpsertIfSessionAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
    {
        if (FaultReads)
        {
            throw new InvalidOperationException("presence store fault (test).");
        }

        if (!_entries.TryGetValue(entry.InstanceId, out var current) || current.SessionId != entry.SessionId)
        {
            return false;
        }

        if (OnUpsertIfSessionAfterRead is { } hook)
        {
            await hook().ConfigureAwait(false);
        }

        return ((ICollection<KeyValuePair<Guid, WorkloadPresenceEntry>>)_entries)
            .Remove(new KeyValuePair<Guid, WorkloadPresenceEntry>(entry.InstanceId, current))
            && _entries.TryAdd(entry.InstanceId, entry);
    }

    public bool FaultUpserts { get; set; }

    public ValueTask<bool> TryCreateAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
    {
        if (FaultReads || FaultUpserts)
        {
            throw new InvalidOperationException("presence store fault (test).");
        }

        return ValueTask.FromResult(_entries.TryAdd(entry.InstanceId, entry));
    }

    public ValueTask<IReadOnlyList<WorkloadPresenceEntry>> GetAllAsync(CancellationToken cancellationToken = default)
        => FaultReads
            ? throw new InvalidOperationException("presence store fault (test).")
            : ValueTask.FromResult<IReadOnlyList<WorkloadPresenceEntry>>(_entries.Values.ToList());

    public ValueTask RemoveAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        _entries.TryRemove(instanceId, out _);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<bool> RemoveIfSessionAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (BeforeRemoveIfSession is { } hook)
        {
            BeforeRemoveIfSession = null;
            await hook();
        }
        if (FaultRemovals)
        {
            throw new InvalidOperationException("presence remove fault (test).");
        }
        if (_entries.TryGetValue(instanceId, out var entry) && entry.SessionId == sessionId)
        {
            return ((ICollection<KeyValuePair<Guid, WorkloadPresenceEntry>>)_entries)
                .Remove(new KeyValuePair<Guid, WorkloadPresenceEntry>(instanceId, entry));
        }

        return false;
    }
}
