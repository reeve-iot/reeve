using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal readonly record struct ObservationPosition(Guid Session, long Q);

internal readonly record struct ObservationDelivery(ObservationStreamEntry? Entry, ObservationGapReason? Gap, long Generation,
    ObservationPosition? At = null);

internal enum ObservationEnqueueResult { Enqueued, EnqueuedWithLoss, Dropped }

internal sealed class ObservationDeliveryQueue(long capacityBytes, ObservationProcessBudget processBudget)
{
    public const long GapBytes = 64;

    private readonly Lock _lock = new();
    private readonly LinkedList<Item> _items = new();
    private long _bytes;
    private long _generation;
    private int _gaps;
    private int _taken;
    private bool _overflowRun;
    private ObservationPosition _covered;
    private ObservationPosition _applied;
    private TaskCompletionSource? _waiter;

    public static long Cost(ObservationStreamEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return ObservationWriteQueue.EntryOverheadBytes + StringBytes(entry.PayloadJson) + StringBytes(entry.FrameKind) +
               StringBytes(entry.MessageId);
    }

    public int Count
    {
        get { lock (_lock) return _items.Count; }
    }

    public long QueuedBytes
    {
        get { lock (_lock) return _bytes; }
    }

    public int Outstanding
    {
        get { lock (_lock) return _items.Count + _taken; }
    }

    public ObservationPosition Applied
    {
        get { lock (_lock) return _applied; }
    }

    public void Finished(ObservationDelivery delivery = default)
    {
        lock (_lock)
        {
            if (_taken > 0) _taken--;
            if (delivery.Generation == _generation && delivery.At is { } at) _applied = at;
            if (_items.Count + _taken == 0) _applied = _covered;
        }
    }

    public void Cover(ObservationPosition position)
    {
        lock (_lock)
        {
            _covered = position;
            if (_items.Count + _taken == 0) _applied = position;
        }
    }

    public void ClearTo(ObservationPosition position)
    {
        lock (_lock)
        {
            ClearLocked();
            _covered = position;
            _applied = position;
        }
    }

    public long Generation
    {
        get { lock (_lock) return _generation; }
    }

    public ObservationEnqueueResult TryEnqueue(ObservationStreamEntry entry, ObservationPosition at = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        TaskCompletionSource? ready;
        ObservationEnqueueResult queued;
        lock (_lock)
        {
            queued = TryEnqueueLocked(entry, at);
            if (at != default) _covered = at;
            ready = TakeWaiterLocked();
        }

        ready?.TrySetResult();
        return queued;
    }

    public void EnqueueGap(ObservationGapReason reason)
    {
        TaskCompletionSource? ready;
        lock (_lock)
        {
            if (!EnqueueGapLocked(reason)) return;
            ready = TakeWaiterLocked();
        }

        ready?.TrySetResult();
    }

    public async ValueTask<ObservationDelivery?> DequeueAsync(CancellationToken ct)
    {
        while (true)
        {
            Task queued;
            lock (_lock)
            {
                if (ct.IsCancellationRequested) return null;
                if (_items.First is { } head)
                {
                    _items.Remove(head);
                    if (head.Value.Gap is not null) _gaps--;
                    _taken++;
                    ReleaseLocked(head.Value.Bytes);
                    return new ObservationDelivery(head.Value.Entry, head.Value.Gap, _generation, head.Value.At);
                }

                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                queued = _waiter.Task;
            }

            try
            {
                await queued.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    public (bool Stranded, long Generation) Clear()
    {
        lock (_lock)
        {
            var stranded = _items.Count + _taken > 0;
            ClearLocked();
            return (stranded, _generation);
        }
    }

    private void ClearLocked()
    {
        foreach (var item in _items) processBudget.Release(item.Bytes);
        _items.Clear();
        _generation++;
        _bytes = 0;
        _gaps = 0;
        _overflowRun = false;
    }

    private ObservationEnqueueResult TryEnqueueLocked(ObservationStreamEntry entry, ObservationPosition at)
    {
        var cost = Cost(entry);
        var fits = cost <= capacityBytes;
        if (fits && TryReserveLocked(cost))
        {
            _items.AddLast(new Item(entry, null, cost, at));
            _overflowRun = false;
            return ObservationEnqueueResult.Enqueued;
        }

        var room = false;
        while (fits && !room && FirstEntryLocked() is { } oldest)
        {
            OpenOverflowRunLocked(oldest);
            ReleaseLocked(oldest.Value.Bytes);
            _items.Remove(oldest);
            room = TryReserveLocked(cost);
        }

        if (room)
        {
            _items.AddLast(new Item(entry, null, cost, at));
            return ObservationEnqueueResult.EnqueuedWithLoss;
        }

        OpenOverflowRunLocked(null);
        return ObservationEnqueueResult.Dropped;
    }

    private bool EnqueueGapLocked(ObservationGapReason reason)
    {
        if (_items.Last is { } tail && tail.Value.Gap == reason) return false;
        var charged = TryReserveLocked(GapBytes);
        if (!charged && _gaps > 0) return false;
        _items.AddLast(new Item(null, reason, charged ? GapBytes : 0, null));
        _gaps++;
        return true;
    }

    private void OpenOverflowRunLocked(LinkedListNode<Item>? at)
    {
        if (_overflowRun) return;
        _overflowRun = true;
        var gap = new Item(null, ObservationGapReason.ReaderOverflow, 0, null);
        if (at is null) _items.AddLast(gap);
        else _items.AddBefore(at, gap);
        _gaps++;
    }

    private LinkedListNode<Item>? FirstEntryLocked()
    {
        for (var node = _items.First; node is not null; node = node.Next)
            if (node.Value.Entry is not null)
                return node;
        return null;
    }

    private bool TryReserveLocked(long cost)
    {
        if (cost > capacityBytes - _bytes || !processBudget.TryReserve(cost)) return false;
        _bytes += cost;
        return true;
    }

    private void ReleaseLocked(long bytes)
    {
        _bytes -= bytes;
        processBudget.Release(bytes);
    }

    private TaskCompletionSource? TakeWaiterLocked()
    {
        if (_waiter is null || _items.Count == 0) return null;
        var waiter = _waiter;
        _waiter = null;
        return waiter;
    }

    private static long StringBytes(string? value) => 2L * (value?.Length ?? 0);

    private sealed record Item(ObservationStreamEntry? Entry, ObservationGapReason? Gap, long Bytes, ObservationPosition? At);
}
