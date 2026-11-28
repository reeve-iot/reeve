using System.Collections.Concurrent;
using Reeve.Application.Abstractions;
using StackExchange.Redis;

namespace Reeve.Api.Services;

public sealed class RedisWorkflowWatcherRegistry : IWorkflowWatcherRegistry, IDisposable
{
    private static readonly TimeSpan WatchLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan KeyLease = TimeSpan.FromMinutes(3);
    private const string IndexKey = "reeve:workflow-watchers:index";
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, byte>> _connections = new();
    private readonly object _snapshotGate = new();
    private readonly HashSet<(Guid WorkflowId, string ConnectionId)> _snapshot = new();
    private readonly HashSet<Guid> _watchedWorkflowIds = new();
    private readonly List<(long Revision, WorkflowWatcherChange Change)> _changes = new();
    private long _revision;
    private readonly IConnectionMultiplexer _redis;
    private readonly IClusterBus _clusterBus;
    private readonly IDisposable _subscription;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public RedisWorkflowWatcherRegistry(IConnectionMultiplexer redis, IClusterBus clusterBus)
    {
        _redis = redis;
        _clusterBus = clusterBus;
        _subscription = clusterBus.Subscribe<WorkflowWatcherChange>(ClusterChannels.WorkflowWatchersChanged,
            ApplyChangeAsync, RefreshAsync);
    }

    public async Task AddAsync(Guid workflowId, string connectionId)
    {
        var database = Database;
        var member = Member(workflowId, connectionId);
        await database.SortedSetAddAsync(IndexKey, member, ExpiryScore());
        await database.KeyExpireAsync(IndexKey, KeyLease);
        _connections.GetOrAdd(connectionId, static _ => new ConcurrentDictionary<Guid, byte>())[workflowId] = 0;
        ApplyChange(new WorkflowWatcherChange(workflowId, connectionId, true));
        await _clusterBus.PublishAsync(ClusterChannels.WorkflowWatchersChanged, new WorkflowWatcherChange(workflowId, connectionId, true));
    }

    public async Task RemoveAsync(Guid workflowId, string connectionId)
    {
        var database = Database;
        await database.SortedSetRemoveAsync(IndexKey, Member(workflowId, connectionId));
        if (_connections.TryGetValue(connectionId, out var workflows))
        {
            workflows.TryRemove(workflowId, out _);
            if (workflows.IsEmpty) _connections.TryRemove(connectionId, out _);
        }
        ApplyChange(new WorkflowWatcherChange(workflowId, connectionId, false));
        await _clusterBus.PublishAsync(ClusterChannels.WorkflowWatchersChanged, new WorkflowWatcherChange(workflowId, connectionId, false));
    }

    public async Task RemoveConnectionAsync(string connectionId)
    {
        if (!_connections.TryRemove(connectionId, out var workflows)) return;
        foreach (var workflowId in workflows.Keys) await RemoveAsync(workflowId, connectionId);
    }

    public bool HasWatchers(Guid workflowId)
    {
        lock (_snapshotGate) return _watchedWorkflowIds.Contains(workflowId);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            long revision;
            lock (_snapshotGate) revision = _revision;
            var database = Database;
            foreach (var connection in _connections)
            {
                foreach (var workflowId in connection.Value.Keys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var expiry = ExpiryScore();
                    await database.SortedSetAddAsync(IndexKey, Member(workflowId, connection.Key), expiry);
                    await database.KeyExpireAsync(IndexKey, KeyLease);
                }
            }
            await database.SortedSetRemoveRangeByScoreAsync(IndexKey, double.NegativeInfinity, CurrentScore());
            await database.KeyExpireAsync(IndexKey, KeyLease);
            var active = await database.SortedSetRangeByScoreAsync(IndexKey, double.NegativeInfinity, double.PositiveInfinity);
            lock (_snapshotGate)
            {
                _snapshot.Clear();
                _watchedWorkflowIds.Clear();
                foreach (var item in active)
                    if (TryParseMember(item.ToString(), out var workflowId, out var connectionId))
                    {
                        _snapshot.Add((workflowId, connectionId));
                        _watchedWorkflowIds.Add(workflowId);
                    }
                foreach (var change in _changes.Where(change => change.Revision > revision))
                    ApplySnapshotChange(change.Change);
                _changes.RemoveAll(change => change.Revision <= revision);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _refreshGate.Dispose();
    }

    private Task ApplyChangeAsync(WorkflowWatcherChange change, CancellationToken _) { ApplyChange(change); return Task.CompletedTask; }

    private void ApplyChange(WorkflowWatcherChange change)
    {
        lock (_snapshotGate)
        {
            _changes.Add((++_revision, change));
            ApplySnapshotChange(change);
        }
    }

    private void ApplySnapshotChange(WorkflowWatcherChange change)
    {
        var item = (change.WorkflowId, change.ConnectionId);
        if (change.Joined)
        {
            _snapshot.Add(item);
            _watchedWorkflowIds.Add(change.WorkflowId);
        }
        else if (_snapshot.Remove(item) && !_snapshot.Any(watcher => watcher.WorkflowId == change.WorkflowId))
            _watchedWorkflowIds.Remove(change.WorkflowId);
    }

    private IDatabase Database => _redis.GetDatabase();
    private static RedisValue Member(Guid workflowId, string connectionId) => $"{workflowId:N}|{connectionId}";
    private static bool TryParseMember(string member, out Guid workflowId, out string connectionId)
    {
        var separator = member.IndexOf('|');
        connectionId = separator < 0 ? string.Empty : member[(separator + 1)..];
        workflowId = Guid.Empty;
        return separator > 0 && Guid.TryParseExact(member[..separator], "N", out workflowId);
    }
    private static double CurrentScore() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static double ExpiryScore() => DateTimeOffset.UtcNow.Add(WatchLease).ToUnixTimeMilliseconds();
    public sealed record WorkflowWatcherChange(Guid WorkflowId, string ConnectionId, bool Joined);
}
