namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationWriteQueue : IDisposable
{
    public const int EntryOverheadBytes = 200;

    public const int MarkerBytes = 64;

    public const long MarkerAllowanceBytes = 4 * 1024;

    public const int MarkerStringChars = 256;

    private readonly long _capacity;
    private readonly ObservationProcessBudget _process;
    private readonly Lock _lock = new();
    private Queue<Item> _items = new();
    private readonly Queue<Item> _held = new();
    private Item? _tailMarker;
    private long _dataBytes;
    private long _heldBytes;
    private long _markerBytes;
    private long _assignedQ;
    private long _completedQ;
    private ObservationDrop _pausedAs;
    private bool _disposed;

    private readonly List<(long Q, StreamId Id)> _ids = [];
    private int _idsHead;
    private long _lastRecordedQ;
    private (long Q, StreamId Id)? _floor;
    private long _hole;

    private TaskCompletionSource? _waiter;
    private int _waitEntries;
    private long _waitBytes;

    public ObservationWriteQueue(long sessionCapacityBytes, ObservationProcessBudget processBudget)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sessionCapacityBytes);
        _capacity = sessionCapacityBytes;
        _process = processBudget;
    }

    public static long DataCost(string kind, string messageId, int payloadBytes) =>
        (long)payloadBytes + EntryOverheadBytes + StringBytes(kind) + StringBytes(messageId);

    public static long MarkerCost(string kind, string messageId) => MarkerBytes + StringBytes(kind) + StringBytes(messageId);

    private static long StringBytes(string value) => 2L * value.Length;

    public long AssignedQ
    {
        get { lock (_lock) return _assignedQ; }
    }

    public long CompletedQ
    {
        get { lock (_lock) return _completedQ; }
    }

    public int Count
    {
        get { lock (_lock) return CountLocked; }
    }

    public long QueuedBytes
    {
        get { lock (_lock) return _dataBytes + _markerBytes + _heldBytes; }
    }

    internal int RetainedIdCount
    {
        get { lock (_lock) return _ids.Count - _idsHead; }
    }

    public long Assign(string kind, string messageId, long receivedAtMs, byte[] payload) =>
        Assign(kind, messageId, receivedAtMs, payload.Length, payload, static bytes => bytes);

    public long Assign<TState>(string kind, string messageId, long receivedAtMs, int payloadBytes, TState state,
        Func<TState, byte[]> materialise)
    {
        lock (_lock)
        {
            var q = ++_assignedQ;
            if (_disposed) return q;

            var held = new Item(q, kind, messageId, receivedAtMs, ObservationDrop.None, materialise(state),
                DataCost(kind, messageId, payloadBytes));
            _held.Enqueue(held);
            _heldBytes += held.Bytes;
            return q;
        }
    }

    public void Complete(long q)
    {
        TaskCompletionSource? ready;
        lock (_lock)
        {
            q = Math.Min(q, _assignedQ);
            if (q > _completedQ)
            {
                _completedQ = q;
                var floorTo = _hole == 0 ? q : Math.Min(q, _hole - 1);
                while (_idsHead < _ids.Count && _ids[_idsHead].Q <= q)
                {
                    if (_ids[_idsHead].Q <= floorTo) _floor = _ids[_idsHead];
                    _idsHead++;
                }

                CompactIds();
            }

            ReleaseUpTo(q);
            ready = TakeWaiterIfReady();
        }

        ready?.TrySetResult();
    }

    public void Dropped(long q)
    {
        TaskCompletionSource? ready;
        lock (_lock)
        {
            if (q > 0 && (_hole == 0 || q < _hole)) _hole = q;
            ReleaseUpTo(_assignedQ);
            ready = TakeWaiterIfReady();
        }

        ready?.TrySetResult();
    }

    public void ReleaseAll()
    {
        TaskCompletionSource? ready;
        lock (_lock)
        {
            if (_held.TryPeek(out var lowest) && (_hole == 0 || lowest.Q < _hole)) _hole = lowest.Q;
            ReleaseUpTo(_assignedQ);
            ready = TakeWaiterIfReady();
        }

        ready?.TrySetResult();
    }

    public IReadOnlyList<ObservationEntry> Peek(int maxEntries, long maxBytes)
    {
        lock (_lock)
        {
            var taken = new List<ObservationEntry>(Math.Min(Math.Max(1, maxEntries), CountLocked));
            long bytes = 0;
            foreach (var item in _items)
                if (!Take(item)) return taken;
            if (_tailMarker is { } tail) Take(tail);
            return taken;

            bool Take(Item item)
            {
                if (taken.Count > 0 && (taken.Count >= maxEntries || item.Bytes > maxBytes - bytes)) return false;
                taken.Add(new ObservationEntry(item.Q, item.Kind, item.MessageId, item.ReceivedAtMs, item.Drop, item.Payload));
                bytes += item.Bytes;
                return true;
            }
        }
    }

    public void Acknowledge(IReadOnlyList<ObservationEntry> taken, IReadOnlyList<(long Q, StreamId Id)> ids)
    {
        lock (_lock)
        {
            if (taken.Count > 0)
            {
                var last = taken[^1].Q;
                while (_items.TryPeek(out var head) && head.Q <= last) Release(_items.Dequeue());
                if (_items.Count == 0 && _tailMarker is { } tail && tail.Q <= last)
                {
                    Release(tail);
                    _tailMarker = null;
                }
            }

            foreach (var (q, id) in ids)
            {
                if (q <= _lastRecordedQ) continue;
                _lastRecordedQ = q;
                if (_hole != 0 && q >= _hole) continue;
                if (q > _completedQ) _ids.Add((q, id));
                else _floor = (q, id);
            }
        }
    }

    public void Pause(ObservationDrop reason)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(reason, ObservationDrop.None);
        lock (_lock)
        {
            _pausedAs = reason;
            if (_items.All(i => i.Drop != ObservationDrop.None)) return;
            var previous = _items;
            var tail = _tailMarker;
            _items = new Queue<Item>();
            _tailMarker = null;
            foreach (var item in previous)
            {
                Release(item);
                QueueDrop(item.Q, item.Kind, item.MessageId, item.ReceivedAtMs, item.Drop == ObservationDrop.None ? reason : item.Drop);
            }
            if (tail is null) return;
            Release(tail);
            QueueDrop(tail.Q, tail.Kind, tail.MessageId, tail.ReceivedAtMs, tail.Drop);
        }
    }

    public void Resume()
    {
        lock (_lock) _pausedAs = ObservationDrop.None;
    }

    public void Clear()
    {
        lock (_lock) ClearLocked();
    }

    public (long Q, StreamId? ResumeId) CheckpointPosition()
    {
        lock (_lock)
        {
            if (_hole == 0) return (_completedQ, _floor?.Id);
            var q = Math.Min(_completedQ, _hole - 1);
            return (q, _floor is { } floor && floor.Q <= q ? floor.Id : null);
        }
    }

    public void ForgetAppendedIds()
    {
        lock (_lock)
        {
            _ids.Clear();
            _idsHead = 0;
            _floor = null;
        }
    }

    public Task WhenReady(int entries, long bytes)
    {
        lock (_lock)
        {
            if (_disposed || IsReady(entries, bytes)) return Task.CompletedTask;
            _waitEntries = entries;
            _waitBytes = bytes;
            _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _waiter.Task;
        }
    }

    public void Dispose()
    {
        TaskCompletionSource? waiter;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ClearLocked();
            waiter = _waiter;
            _waiter = null;
        }
        waiter?.TrySetResult();
    }

    private long? TryReserveData(long cost)
    {
        if (cost > _capacity - _dataBytes || !_process.TryReserve(cost)) return null;
        _dataBytes += cost;
        return cost;
    }

    private int CountLocked => _items.Count + (_tailMarker is null ? 0 : 1);

    private void ReleaseUpTo(long q)
    {
        while (_held.TryPeek(out var item) && item.Q <= q)
        {
            _held.Dequeue();
            _heldBytes -= item.Bytes;
            if (_pausedAs == ObservationDrop.None && TryReserveData(item.Bytes) is not null)
            {
                EnqueueData(item);
                continue;
            }

            QueueDrop(item.Q, MarkerString(item.Kind), MarkerString(item.MessageId), item.ReceivedAtMs,
                _pausedAs == ObservationDrop.None ? ObservationDrop.Overflow : _pausedAs);
        }
    }

    private void EnqueueData(Item item)
    {
        if (_tailMarker is { } tail) _items.Enqueue(tail);
        _tailMarker = null;
        _items.Enqueue(item);
    }

    private void QueueDrop(long q, string kind, string messageId, long receivedAtMs, ObservationDrop reason)
    {
        kind = MarkerString(kind);
        messageId = MarkerString(messageId);
        var cost = MarkerCost(kind, messageId);
        if (_tailMarker is { } tail && tail.Drop == reason)
        {
            if (cost - tail.Bytes > MarkerAllowanceBytes - _markerBytes)
            {
                _tailMarker = tail with { Q = q };
                return;
            }
            _markerBytes += cost - tail.Bytes;
            _tailMarker = new Item(q, kind, messageId, receivedAtMs, reason, null, cost);
            return;
        }

        if (cost > MarkerAllowanceBytes - _markerBytes) return;
        if (_tailMarker is { } other) _items.Enqueue(other);
        _markerBytes += cost;
        _tailMarker = new Item(q, kind, messageId, receivedAtMs, reason, null, cost);
    }

    private static string MarkerString(string value)
    {
        if (value.Length <= MarkerStringChars) return value;
        var length = char.IsHighSurrogate(value[MarkerStringChars - 1]) ? MarkerStringChars - 1 : MarkerStringChars;
        return value[..length];
    }

    private void Release(Item item)
    {
        if (item.Drop == ObservationDrop.None)
        {
            _dataBytes -= item.Bytes;
            _process.Release(item.Bytes);
        }
        else
        {
            _markerBytes -= item.Bytes;
        }
    }

    private void ClearLocked()
    {
        while (_items.TryDequeue(out var item)) Release(item);
        if (_tailMarker is { } tail) Release(tail);
        _tailMarker = null;
        while (_held.TryDequeue(out var held)) _heldBytes -= held.Bytes;
    }

    private bool IsReady(int entries, long bytes) =>
        CountLocked >= entries || _dataBytes + _markerBytes >= bytes;

    private TaskCompletionSource? TakeWaiterIfReady()
    {
        if (_waiter is null || !IsReady(_waitEntries, _waitBytes)) return null;
        var waiter = _waiter;
        _waiter = null;
        return waiter;
    }

    private void CompactIds()
    {
        if (_idsHead < 64 || _idsHead * 2 < _ids.Count) return;
        _ids.RemoveRange(0, _idsHead);
        _idsHead = 0;
    }

    private sealed record Item(long Q, string Kind, string MessageId, long ReceivedAtMs, ObservationDrop Drop, byte[]? Payload,
        long Bytes);
}
