using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct PluginFeedItemKey(Guid LogicalDeviceId, string SourceId);

internal sealed class PluginFeedSubscriberQueue<T> : IDisposable
{
    internal const int Capacity = 256;
    internal static readonly TimeSpan OverflowWarningInterval = TimeSpan.FromMinutes(1);

    private readonly Guid _pluginInstanceId;
    private readonly string _feedName;
    private readonly Func<T, PluginFeedItemKey> _keyOf;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly LinkedList<Slot> _slots = new();
    private readonly Dictionary<PluginFeedItemKey, (LinkedListNode<Slot> Newest, int Count)> _byKey = new();
    private readonly SemaphoreSlim _queued = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private Func<T, CancellationToken, Task>? _handler;
    private long _lostSinceWarning;
    private long? _lastWarningAt;
    private int _disposed;

    public PluginFeedSubscriberQueue(
        Guid pluginInstanceId,
        string feedName,
        Func<T, CancellationToken, Task> handler,
        Func<T, PluginFeedItemKey> keyOf,
        ILogger logger,
        TimeProvider timeProvider)
    {
        _pluginInstanceId = pluginInstanceId;
        _feedName = feedName;
        _handler = handler;
        _keyOf = keyOf;
        _logger = logger;
        _timeProvider = timeProvider;
        var shutdownToken = _shutdown.Token;
        Completion = Task.Run(() => ConsumeAsync(shutdownToken), CancellationToken.None);
    }

    internal Task Completion { get; }

    public void Enqueue(T item)
    {
        var key = _keyOf(item);
        bool lost;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            lost = _slots.Count >= Capacity;
            if (lost && _byKey.TryGetValue(key, out var queued))
            {
                queued.Newest.Value.Item = item;
            }
            else
            {
                if (lost && OldestSuperseded() is { } superseded) Remove(superseded);
                var node = _slots.AddLast(new Slot(key, item));
                _byKey[key] = (node, _byKey.TryGetValue(key, out var existing) ? existing.Count + 1 : 1);
                if (_slots.Count > Capacity) lost = false;
                _queued.Release();
            }
        }

        if (lost) CountLost();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Volatile.Write(ref _handler, null);
        lock (_gate)
        {
            _slots.Clear();
            _byKey.Clear();
        }

        _shutdown.CancelAsync().ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(), _shutdown, TaskScheduler.Default);
    }

    private LinkedListNode<Slot>? OldestSuperseded()
    {
        for (var node = _slots.First; node is not null; node = node.Next)
        {
            if (_byKey[node.Value.Key].Newest != node) return node;
        }

        return null;
    }

    private void Remove(LinkedListNode<Slot> node)
    {
        _slots.Remove(node);
        var key = node.Value.Key;
        var entry = _byKey[key];
        if (entry.Count == 1) _byKey.Remove(key);
        else _byKey[key] = (entry.Newest, entry.Count - 1);
        _queued.Wait(0);
    }

    private bool TryTake(out T item)
    {
        lock (_gate)
        {
            if (_slots.First is not { } first)
            {
                item = default!;
                return false;
            }

            item = first.Value.Item;
            _slots.RemoveFirst();
            var key = first.Value.Key;
            var entry = _byKey[key];
            if (entry.Count == 1) _byKey.Remove(key);
            else _byKey[key] = (entry.Newest, entry.Count - 1);
            return true;
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _queued.WaitAsync(ct).ConfigureAwait(false);
                if (!TryTake(out var item)) continue;
                try
                {
                    if (Invoke(item, ct) is not { } pending) break;
                    await pending.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Plugin instance {InstanceId}: its {Feed} feed handler failed for device {DeviceId}.",
                        _pluginInstanceId, _feedName, _keyOf(item).LogicalDeviceId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                _queued.Dispose();
            }
        }
    }

    private Task? Invoke(T item, CancellationToken ct) => Volatile.Read(ref _handler) is { } handler ? handler(item, ct) ?? Task.CompletedTask : null;

    private void CountLost()
    {
        long count;
        lock (_gate)
        {
            _lostSinceWarning++;
            var now = _timeProvider.GetTimestamp();
            if (_lastWarningAt is { } last && _timeProvider.GetElapsedTime(last, now) < OverflowWarningInterval) return;
            _lastWarningAt = now;
            count = _lostSinceWarning;
            _lostSinceWarning = 0;
        }

        _logger.LogWarning(
            "Plugin instance {InstanceId}: its {Feed} feed handler does not keep up with its queue of {Capacity}; {Dropped} intermediate snapshots were replaced by a newer one of the same device source.",
            _pluginInstanceId, _feedName, Capacity, count);
    }

    private sealed class Slot(PluginFeedItemKey key, T item)
    {
        public PluginFeedItemKey Key { get; } = key;
        public T Item { get; set; } = item;
    }
}
