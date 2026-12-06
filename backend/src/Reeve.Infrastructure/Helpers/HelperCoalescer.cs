using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Helpers;

public delegate Task HelperCoalescerFlush(Guid helperId, long delta, CancellationToken cancellationToken);

public sealed class HelperCoalescer : IAsyncDisposable
{
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(200);

    private readonly HelperCoalescerFlush _flush;
    private readonly ILogger<HelperCoalescer>? _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, Slot> _slots = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _activeFlushes = new();
    private bool _disposed;

    internal Func<Task>? FlushMidpointHookForTests;

    private int _finishedFlushRuns;

    internal int FinishedFlushRunsForTests => Volatile.Read(ref _finishedFlushRuns);

    public HelperCoalescer(HelperCoalescerFlush flush, ILogger<HelperCoalescer>? logger = null, TimeProvider? timeProvider = null)
    {
        _flush = flush ?? throw new ArgumentNullException(nameof(flush));
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    public Task EnqueueAsync(Guid helperId, long delta, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = _slots.GetOrAdd(helperId, _ => new Slot());

        Interlocked.Add(ref slot.PendingDelta, delta);

        if (Interlocked.CompareExchange(ref slot.IsFlushScheduled, 1, 0) == 0)
        {
            var armedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            var previous = Interlocked.Exchange(ref slot.ArmedFlushCts, armedCts);
            previous?.Dispose();
            TrackFlush(ScheduleFlushAsync(helperId, slot, armedCts));
        }
        return Task.CompletedTask;
    }

    private void TrackFlush(Task flushTask)
    {
        _activeFlushes.TryAdd(flushTask, 0);
        _ = flushTask.ContinueWith(
            static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
            _activeFlushes,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ScheduleFlushAsync(Guid helperId, Slot slot, CancellationTokenSource armedCts)
    {
        try
        {
            try
            {
                await Task.Delay(Window, _time, armedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (Interlocked.CompareExchange(ref slot.ArmedFlushCts, null, armedCts) != armedCts)
            {
                return;
            }

            await FlushSlotAsync(helperId, slot, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Helper coalescer flush failed for helper {HelperId}.", helperId);
            Interlocked.Exchange(ref slot.IsFlushScheduled, 0);
        }
        finally
        {
            armedCts.Dispose();
            Interlocked.Increment(ref _finishedFlushRuns);
        }
    }

    private async Task FlushSlotAsync(Guid helperId, Slot slot, CancellationToken cancellationToken)
    {
        var armedCts = Interlocked.Exchange(ref slot.ArmedFlushCts, null);
        if (armedCts is not null)
        {
            try { await armedCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        try
        {
            await slot.FlushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            Interlocked.Exchange(ref slot.IsFlushScheduled, 0);

            if (FlushMidpointHookForTests is { } midpointHook)
                await midpointHook().ConfigureAwait(false);

            var delta = Interlocked.Exchange(ref slot.PendingDelta, 0);

            if (delta == 0)
                return;

            var flushCompletion = slot.NextFlushSignal();
            try
            {
                await _flush(helperId, delta, cancellationToken).ConfigureAwait(false);
                flushCompletion.TrySetResult();
            }
            catch (Exception ex)
            {
                flushCompletion.TrySetException(ex);
                throw;
            }
        }
        finally
        {
            try { slot.FlushGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    public Task FlushAllAsync(CancellationToken cancellationToken = default)
    {
        var tasks = _slots.ToArray()
            .Select(kv => FlushSlotAsync(kv.Key, kv.Value, cancellationToken))
            .ToArray();
        return Task.WhenAll(tasks);
    }

    public Task WaitForFlushAsync(Guid helperId)
    {
        var slot = _slots.GetOrAdd(helperId, _ => new Slot());
        return slot.CurrentFlushSignal().Task;
    }

    internal Task FlushSlotForTestsAsync(Guid helperId, CancellationToken cancellationToken = default)
        => _slots.TryGetValue(helperId, out var slot)
            ? FlushSlotAsync(helperId, slot, cancellationToken)
            : Task.CompletedTask;

    internal (long PendingDelta, bool IsFlushScheduled) PeekSlotForTests(Guid helperId)
        => _slots.TryGetValue(helperId, out var slot)
            ? (Interlocked.Read(ref slot.PendingDelta), Volatile.Read(ref slot.IsFlushScheduled) == 1)
            : (0L, false);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _cts.CancelAsync();

        try
        {
            var pending = _activeFlushes.Keys.ToArray();
            if (pending.Length > 0)
                await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch { }

        try { await FlushAllAsync(CancellationToken.None); }
        catch { }
        foreach (var (_, slot) in _slots.ToArray())
        {
            var armed = Interlocked.Exchange(ref slot.ArmedFlushCts, null);
            try { armed?.Dispose(); }
            catch (ObjectDisposedException) { }
            slot.FlushGate.Dispose();
        }
        _cts.Dispose();
    }

    private sealed class Slot
    {
        public long PendingDelta;
        public int IsFlushScheduled;

        public CancellationTokenSource? ArmedFlushCts;

        public readonly SemaphoreSlim FlushGate = new(1, 1);

        private TaskCompletionSource _flushCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _signalLock = new();

        public TaskCompletionSource NextFlushSignal()
        {
            lock (_signalLock)
            {
                var current = _flushCompletion;
                _flushCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return current;
            }
        }

        public TaskCompletionSource CurrentFlushSignal()
        {
            lock (_signalLock)
            {
                return _flushCompletion;
            }
        }
    }
}
