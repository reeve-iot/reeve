using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DeviceIngestQueue
{
    private const string StateKey = "state";
    private const int MaxStateBatchSize = 50;
    private const int StateUpdateCapacity = 10000;
    private const int FeedMirrorCapacity = 10000;
    private const int MaxPoisonStateRetries = 3;
    private const long FailureLogIntervalMs = 60_000;
    internal static readonly TimeSpan FailedPassRetryDelay = TimeSpan.FromSeconds(1);

    private readonly Guid instanceId;
    private readonly string pluginTypeId;
    private readonly DeviceIngestOptions deviceIngest;
    private readonly DeviceIngestQueueBudget _queueBudget;
    private readonly Reeve.Application.Telemetry.DomainMetrics? metrics;
    private readonly ILogger logger;
    private readonly TimeProvider _timeProvider;

    private readonly Channel<QueuedStateUpdate> _stateUpdateChannel = Channel.CreateBounded<QueuedStateUpdate>(new BoundedChannelOptions(StateUpdateCapacity) { FullMode = BoundedChannelFullMode.Wait });
    private readonly Lock _stateQueueGate = new();
    private readonly Channel<bool> _workSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly ConcurrentDictionary<string, QueuedStateUpdate> _latestDroppedStates = new();
    private readonly ConcurrentDictionary<string, long> _latestStateSequences = new();
    private long _queuedStateBytes;
    private long _queueSequence;
    private readonly Channel<QueuedFeedPublish> _feedMirrorChannel = Channel.CreateBounded<QueuedFeedPublish>(
        new BoundedChannelOptions(FeedMirrorCapacity) { FullMode = BoundedChannelFullMode.Wait });
    private int _pendingFeedPublishes;
    private readonly Channel<bool> _feedWakeSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private long _queuedFeedBytes;
    private readonly ConcurrentDictionary<FeedKey, QueuedFeedPublish> _latestDroppedFeedPublishes = new();
    private readonly ConcurrentDictionary<FeedKey, long> _latestFeedSequences = new();
    private int _pendingStateUpdates;
    private int _parkedLoops;
    private TaskCompletionSource? _statesWritten;
    private long _droppedUpdateCount;
    private long _lastDropWarningTicks;

    internal DeviceIngestQueue(
        Guid instanceId,
        string pluginTypeId,
        DeviceIngestOptions deviceIngest,
        DeviceIngestQueueBudget queueBudget,
        Reeve.Application.Telemetry.DomainMetrics? metrics,
        ILogger logger,
        TimeProvider timeProvider)
    {
        this.instanceId = instanceId;
        this.pluginTypeId = pluginTypeId;
        this.deviceIngest = deviceIngest;
        _queueBudget = queueBudget;
        this.metrics = metrics;
        this.logger = logger;
        _timeProvider = timeProvider;
    }

    internal int ParkedLoopCount => Volatile.Read(ref _parkedLoops);

    internal int PendingCount
    {
        get
        {
            lock (_stateQueueGate)
            {
                return Volatile.Read(ref _pendingStateUpdates) + Volatile.Read(ref _pendingFeedPublishes)
                    + _latestDroppedStates.Count + _latestDroppedFeedPublishes.Count;
            }
        }
    }

    internal long QueuedStateBytes => Interlocked.Read(ref _queuedStateBytes);
    internal int UnreadStateUpdateCount => _stateUpdateChannel.Reader.Count;
    internal long QueuedFeedBytes => Interlocked.Read(ref _queuedFeedBytes);
    internal int LatestStateSequenceCount => _latestStateSequences.Count;
    internal long DroppedUpdateCount => Interlocked.Read(ref _droppedUpdateCount);

    internal void Enqueue(DeviceStateUpdate update)
    {
        var bytes = Encoding.UTF8.GetByteCount(update.StateJson) + deviceIngest.QueueItemOverheadBytes;
        if (bytes > deviceIngest.SinkQueueByteBudget)
        {
            RecordQueueDrop(StateKey, "oversized");
            return;
        }
        lock (_stateQueueGate)
        {
            var queued = new QueuedStateUpdate(update, Interlocked.Increment(ref _queueSequence), bytes);
            _latestStateSequences[update.DeviceSourceId] = queued.Sequence;
            if (_latestDroppedStates.TryGetValue(update.DeviceSourceId, out var recovery) && recovery.Sequence < queued.Sequence)
                _latestDroppedStates.TryRemove(update.DeviceSourceId, out _);
            Interlocked.Increment(ref _pendingStateUpdates);
            while (_stateUpdateChannel.Reader.Count >= StateUpdateCapacity || !CanReserveState(queued.Bytes)
                || !_queueBudget.TryReserve(queued.Bytes, deviceIngest.ProcessQueueByteBudget))
            {
                if (!DropOldestQueuedItem())
                {
                    Interlocked.Decrement(ref _pendingStateUpdates);
                    RecordQueueDrop(StateKey, "budget");
                    SlotState(queued);
                    return;
                }
            }
            Interlocked.Add(ref _queuedStateBytes, queued.Bytes);
            queued.Reserved = 1;
            if (_stateUpdateChannel.Writer.TryWrite(queued))
                _workSignal.Writer.TryWrite(true);
            else
            {
                ReleaseState(queued);
                Interlocked.Decrement(ref _pendingStateUpdates);
            }
        }
    }

    internal async Task WriteWaitingStatesAsync(TimeSpan bound)
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _statesWritten, written);
        _workSignal.Writer.TryWrite(true);
        try
        {
            await written.Task.WaitAsync(bound, _timeProvider);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: the device states that wait ({Pending}) could not be written within {Bound} and are dropped.",
                instanceId, Volatile.Read(ref _pendingStateUpdates) + _latestDroppedStates.Count, bound);
        }
    }

    internal void Complete()
    {
        _stateUpdateChannel.Writer.TryComplete();
        _feedMirrorChannel.Writer.TryComplete();
        _workSignal.Writer.TryComplete();
        _feedWakeSignal.Writer.TryComplete();
    }

    internal void ReleaseQueued()
    {
        lock (_stateQueueGate)
        {
            while (_stateUpdateChannel.Reader.TryRead(out var state)) ReleaseState(state);
            while (_feedMirrorChannel.Reader.TryRead(out var feed)) ReleaseFeedPublish(feed);
        }
    }

    private void SlotState(QueuedStateUpdate dropped)
    {
        _latestDroppedStates[dropped.Update.DeviceSourceId] = dropped with { StateOnly = true };
        _workSignal.Writer.TryWrite(true);
    }

    private bool CanReserveState(long bytes) => Interlocked.Read(ref _queuedStateBytes) + Interlocked.Read(ref _queuedFeedBytes) + bytes <= deviceIngest.SinkQueueByteBudget
        && _queueBudget.ReservedBytes + bytes <= deviceIngest.ProcessQueueByteBudget;

    private void ReleaseState(QueuedStateUpdate update)
    {
        if (Interlocked.Exchange(ref update.Reserved, 0) == 1)
        {
            Interlocked.Add(ref _queuedStateBytes, -update.Bytes);
            _queueBudget.Release(update.Bytes);
        }
    }

    private void DropQueuedState(QueuedStateUpdate dropped)
    {
        ReleaseState(dropped);
        Interlocked.Decrement(ref _pendingStateUpdates);
        RecordQueueDrop(StateKey, "evicted");
        var isLatest = _latestStateSequences.TryGetValue(dropped.Update.DeviceSourceId, out var sequence)
            && sequence == dropped.Sequence;
        if (isLatest) SlotState(dropped);
        _latestStateSequences.TryRemove(new KeyValuePair<string, long>(dropped.Update.DeviceSourceId, dropped.Sequence));
    }

    private bool DropOldestQueuedItem()
    {
        var hasState = _stateUpdateChannel.Reader.TryPeek(out var state);
        var hasFeed = _feedMirrorChannel.Reader.TryPeek(out var feed);
        if (!hasState && !hasFeed) return false;
        if (hasState && (!hasFeed || state!.Sequence <= feed!.Sequence))
        {
            if (_stateUpdateChannel.Reader.TryRead(out var droppedState)) DropQueuedState(droppedState);
        }
        else if (_feedMirrorChannel.Reader.TryRead(out var droppedFeed))
        {
            DropFeedPublish(droppedFeed);
        }
        return true;
    }

    internal async Task ProcessUpdatesLoopAsync(
        Func<IReadOnlyCollection<DeviceStateUpdate>, StateBatchOutcome, CancellationToken, Task> processBatch,
        CancellationToken cancellationToken)
    {
        var batcher = new StateUpdateBatcher<QueuedStateUpdate>(
            _stateUpdateChannel.Reader, MaxStateBatchSize, deviceIngest.BatchWindow, TimeProvider.System);
        var poisonFailures = new Dictionary<string, int>();
        var failedPasses = new FailedPasses();
        while (!cancellationToken.IsCancellationRequested)
        {
            var outcome = new StateBatchOutcome();
            try
            {
                await ProcessNextStateBatchAsync(batcher, outcome, poisonFailures, failedPasses, processBatch, cancellationToken);
                if (outcome.Failure is not null)
                {
                    await Task.Delay(FailedPassRetryDelay, _timeProvider, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogFailedPass(failedPasses, ex);
                await Task.Delay(FailedPassRetryDelay, _timeProvider, cancellationToken);
            }
        }
    }

    private async Task ProcessNextStateBatchAsync(
        StateUpdateBatcher<QueuedStateUpdate> batcher,
        StateBatchOutcome outcome,
        Dictionary<string, int> poisonFailures,
        FailedPasses failedPasses,
        Func<IReadOnlyCollection<DeviceStateUpdate>, StateBatchOutcome, CancellationToken, Task> processBatch,
        CancellationToken cancellationToken)
    {
        var updates = new List<QueuedStateUpdate>();
        try
        {
            await WaitForStateWorkAsync(cancellationToken);
            await batcher.ReadAsync(updates, cancellationToken, waitForFirst: false);
            foreach (var item in updates) { ReleaseState(item); _latestStateSequences.TryRemove(new KeyValuePair<string, long>(item.Update.DeviceSourceId, item.Sequence)); }
            RecoverLatestDroppedStates(updates);
            if (updates.Count == 0) return;
            metrics?.RecordDeviceIngestBatch(pluginTypeId, updates.Count);
            await processBatch(updates.Select(x => x.StateOnly
                ? x.Update with { StateOnly = true }
                : x.Update).ToArray(), outcome, cancellationToken);
            SettleEndedBatch(updates, outcome, poisonFailures, failedPasses);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ReslotFailedBatch(updates, poisonFailures, ex, outcome, cancellationToken);
            throw;
        }
        finally
        {
            foreach (var item in updates) ReleaseState(item);
            Interlocked.Add(ref _pendingStateUpdates, -updates.Count);
        }
    }

    private void SettleEndedBatch(
        List<QueuedStateUpdate> updates, StateBatchOutcome outcome, Dictionary<string, int> poisonFailures, FailedPasses failedPasses)
    {
        ForgetPoisonOfAnswered(updates, outcome, poisonFailures);
        if (outcome.Failure is { } failure)
        {
            LogFailedPass(failedPasses, failure);
            ReslotUnanswered(updates, outcome);
        }
        else if (failedPasses.Count > 0)
        {
            InfrastructureDeviceEventSink.LogStateProcessingRecovered(logger, instanceId, failedPasses.Count);
            failedPasses.Count = 0;
        }
    }

    private static void ForgetPoisonOfAnswered(
        List<QueuedStateUpdate> updates, StateBatchOutcome outcome, Dictionary<string, int> poisonFailures)
    {
        foreach (var item in updates)
        {
            if (!outcome.IsUnanswered(item.Update.DeviceSourceId)) poisonFailures.Remove(item.Update.DeviceSourceId);
        }
    }

    private void ReslotUnanswered(List<QueuedStateUpdate> updates, StateBatchOutcome outcome)
    {
        foreach (var group in updates.Where(x => outcome.IsUnanswered(x.Update.DeviceSourceId)).GroupBy(x => x.Update.DeviceSourceId))
        {
            ReslotUnlessSuperseded(group.MaxBy(x => x.Sequence)!);
        }
    }

    private void ReslotUnlessSuperseded(QueuedStateUpdate newest)
    {
        var source = newest.Update.DeviceSourceId;
        lock (_stateQueueGate)
        {
            var newerQueued = _latestStateSequences.TryGetValue(source, out var queued) && queued > newest.Sequence;
            var newerSlotted = _latestDroppedStates.TryGetValue(source, out var slotted) && slotted.Sequence >= newest.Sequence;
            if (!newerQueued && !newerSlotted) SlotState(newest);
        }
    }

    private void RecoverLatestDroppedStates(List<QueuedStateUpdate> updates)
    {
        if (_latestDroppedStates.IsEmpty) return;
        var newestInBatch = updates.GroupBy(x => x.Update.DeviceSourceId)
            .ToDictionary(g => g.Key, g => g.Max(x => x.Sequence));
        foreach (var pair in _latestDroppedStates.ToArray())
        {
            if (newestInBatch.TryGetValue(pair.Key, out var sequence) && sequence >= pair.Value.Sequence)
            {
                _latestDroppedStates.TryRemove(pair.Key, out _);
                continue;
            }
            if (TakeFromSlot(_latestDroppedStates, pair.Key, ref _pendingStateUpdates, out var recovered))
            {
                _latestStateSequences.TryRemove(new KeyValuePair<string, long>(recovered.Update.DeviceSourceId, recovered.Sequence));
                updates.Add(recovered with { StateOnly = true });
            }
        }
    }

    private bool TakeFromSlot<TKey, TItem>(
        ConcurrentDictionary<TKey, TItem> slots, TKey key, ref int pending, [MaybeNullWhen(false)] out TItem item)
        where TKey : notnull
    {
        lock (_stateQueueGate)
        {
            if (!slots.TryRemove(key, out item)) return false;
            Interlocked.Increment(ref pending);
            return true;
        }
    }

    private void LogFailedPass(FailedPasses failedPasses, Exception error)
    {
        failedPasses.Count++;
        var now = Environment.TickCount64;
        var logDue = now - failedPasses.LastLogTicks >= FailureLogIntervalMs;
        if (failedPasses.Count == 1)
            logger.LogError(error, "Plugin instance {InstanceId}: error in device state processing loop; retrying.", instanceId);
        else if (logDue)
            logger.LogWarning("Plugin instance {InstanceId}: device state processing has failed {Passes} passes in a row; last error {Error}.", instanceId, failedPasses.Count, error.GetType().Name);
        if (failedPasses.Count == 1 || logDue) failedPasses.LastLogTicks = now;
    }

    private sealed class FailedPasses
    {
        public int Count { get; set; }

        public long LastLogTicks { get; set; }
    }

    private void ReslotFailedBatch(
        List<QueuedStateUpdate> failed, Dictionary<string, int> poisonFailures, Exception error, StateBatchOutcome outcome,
        CancellationToken stopping)
    {
        if (outcome.Committed)
        {
            ForgetPoisonOfAnswered(failed, outcome, poisonFailures);
            ReslotUnanswered(failed, outcome);
            return;
        }
        var counts = !IsTransientStoreFailure(error, stopping);
        foreach (var group in failed.GroupBy(x => x.Update.DeviceSourceId))
        {
            var newest = group.MaxBy(x => x.Sequence)!;
            var source = group.Key;
            if (counts && !outcome.IsUnanswered(source))
            {
                poisonFailures[source] = poisonFailures.GetValueOrDefault(source) + 1;
                if (poisonFailures[source] > MaxPoisonStateRetries)
                {
                    poisonFailures.Remove(source);
                    RecordQueueDrop(StateKey, "failed");
                    continue;
                }
            }
            ReslotUnlessSuperseded(newest);
        }
    }

    internal static bool IsTransientStoreFailure(Exception error, CancellationToken stopping)
    {
        if (stopping.IsCancellationRequested) return true;
        if (RejectsData(error)) return false;
        return FlattenExceptions(error).Any(IsStoreSideFailure);
    }

    internal static bool RejectsData(Exception error) => FlattenExceptions(error).Any(IsRejectedData);

    private static List<Exception> FlattenExceptions(Exception error)
    {
        var all = new List<Exception>();
        var pending = new Stack<Exception>();
        pending.Push(error);
        while (pending.Count > 0 && all.Count < 32)
        {
            var e = pending.Pop();
            all.Add(e);
            if (e is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (e.InnerException is { } next) pending.Push(next);
        }
        return all;
    }

    private static bool IsRejectedData(Exception e) =>
        e is PostgresException { SqlState: { Length: 5 } state }
        && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal));

    private static bool IsStoreSideFailure(Exception e) => e switch
    {
        PostgresException pg => pg.IsTransient || pg.SqlState is "25006" or "57014"
            || pg.SqlState.StartsWith("08", StringComparison.Ordinal) || pg.SqlState.StartsWith("53", StringComparison.Ordinal)
            || pg.SqlState.StartsWith("57P", StringComparison.Ordinal),
        NpgsqlException => true,
        DbException { IsTransient: true } => true,
        TimeoutException or IOException or SocketException or OperationCanceledException => true,
        _ => false,
    };

    private async Task WaitForStateWorkAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_stateUpdateChannel.Reader.Count > 0 || !_latestDroppedStates.IsEmpty) return;
            Volatile.Read(ref _statesWritten)?.TrySetResult();
            Interlocked.Increment(ref _parkedLoops);
            try
            {
                if (!await _workSignal.Reader.WaitToReadAsync(cancellationToken)) throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _parkedLoops);
            }
            _workSignal.Reader.TryRead(out _);
        }
    }

    private async Task<bool> WaitForFeedWorkAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_feedMirrorChannel.Reader.Count > 0 || !_latestDroppedFeedPublishes.IsEmpty) return true;
            Interlocked.Increment(ref _parkedLoops);
            try
            {
                if (!await _feedWakeSignal.Reader.WaitToReadAsync(cancellationToken)) return false;
            }
            finally
            {
                Interlocked.Decrement(ref _parkedLoops);
            }
            _feedWakeSignal.Reader.TryRead(out _);
        }
    }

    internal async Task DrainFeedMirrorLoopAsync(CancellationToken cancellationToken)
    {
        while (await WaitForFeedWorkAsync(cancellationToken))
        {
            if (_feedMirrorChannel.Reader.TryRead(out var publish))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await publish.Action(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Plugin instance {InstanceId}: error publishing to the device state feed.", instanceId);
                }
                finally
                {
                    ReleaseFeedPublish(publish);
                    _latestFeedSequences.TryRemove(new KeyValuePair<FeedKey, long>(publish.Key, publish.Sequence));
                    Interlocked.Decrement(ref _pendingFeedPublishes);
                }
            }
            await DrainLatestDroppedFeedPublishesAsync(cancellationToken);
        }
    }

    private async Task DrainLatestDroppedFeedPublishesAsync(CancellationToken cancellationToken)
    {
        if (_latestDroppedFeedPublishes.IsEmpty) return;
        foreach (var pair in _latestDroppedFeedPublishes.OrderBy(p => p.Value.Sequence).ToArray())
        {
            if (!TakeFromSlot(_latestDroppedFeedPublishes, pair.Key, ref _pendingFeedPublishes, out var publish)) continue;
            _latestFeedSequences.TryRemove(new KeyValuePair<FeedKey, long>(publish.Key, publish.Sequence));
            try
            {
                var action = publish.Action;
                if (!cancellationToken.IsCancellationRequested && action is not null)
                {
                    await action(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Plugin instance {InstanceId}: error publishing recovered device state.", instanceId);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingFeedPublishes);
            }
        }
    }

    internal void EnqueueFeedPublishes(List<QueuedFeedPublish> feedPublishes)
    {
        lock (_stateQueueGate)
        {
            foreach (var original in feedPublishes)
            {
                if (original.Bytes > deviceIngest.SinkQueueByteBudget)
                {
                    RecordQueueDrop("feed", "oversized");
                    continue;
                }
                var publish = original with { Sequence = Interlocked.Increment(ref _queueSequence) };
                _latestFeedSequences[publish.Key] = publish.Sequence;
                _latestDroppedFeedPublishes.TryRemove(publish.Key, out _);
                Interlocked.Increment(ref _pendingFeedPublishes);
                var dropped = false;
                while (_feedMirrorChannel.Reader.Count >= FeedMirrorCapacity
                    || Interlocked.Read(ref _queuedStateBytes) + Interlocked.Read(ref _queuedFeedBytes) + publish.Bytes > deviceIngest.SinkQueueByteBudget
                    || !_queueBudget.TryReserve(publish.Bytes, deviceIngest.ProcessQueueByteBudget))
                {
                    if (!DropOldestQueuedItem())
                    {
                        Interlocked.Decrement(ref _pendingFeedPublishes);
                        RecordQueueDrop("feed", "budget");
                        _latestDroppedFeedPublishes[publish.Key] = publish;
                        _feedWakeSignal.Writer.TryWrite(true);
                        dropped = true;
                        break;
                    }
                }
                if (dropped) continue;
                Interlocked.Add(ref _queuedFeedBytes, publish.Bytes);
                publish.Reserved = 1;
                if (_feedMirrorChannel.Writer.TryWrite(publish))
                    _feedWakeSignal.Writer.TryWrite(true);
                else
                {
                    ReleaseFeedPublish(publish);
                    Interlocked.Decrement(ref _pendingFeedPublishes);
                }
            }
        }
    }

    internal void RecordQueueDrop(string kind, string reason)
    {
        _queueBudget.RecordDropped();
        Interlocked.Increment(ref _droppedUpdateCount);
        metrics?.RecordDeviceIngestQueueDropped(kind, reason);
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastDropWarningTicks);
        if (now - previous >= 60_000 && Interlocked.CompareExchange(ref _lastDropWarningTicks, now, previous) == previous)
            logger.LogWarning("Plugin instance {InstanceId}: device ingest {QueueKind} queue dropped an item ({Reason}).", instanceId, kind, reason);
    }

    private void ReleaseFeedPublish(QueuedFeedPublish publish)
    {
        if (Interlocked.Exchange(ref publish.Reserved, 0) == 1)
        {
            Interlocked.Add(ref _queuedFeedBytes, -publish.Bytes);
            _queueBudget.Release(publish.Bytes);
        }
    }

    private void DropFeedPublish(QueuedFeedPublish publish)
    {
        ReleaseFeedPublish(publish);
        Interlocked.Decrement(ref _pendingFeedPublishes);
        RecordQueueDrop("feed", "evicted");
        if (_latestFeedSequences.TryGetValue(publish.Key, out var sequence) && sequence == publish.Sequence)
        {
            _latestDroppedFeedPublishes[publish.Key] = publish;
            _feedWakeSignal.Writer.TryWrite(true);
        }
        _latestFeedSequences.TryRemove(new KeyValuePair<FeedKey, long>(publish.Key, publish.Sequence));
    }

    private sealed record QueuedStateUpdate(DeviceStateUpdate Update, long Sequence, long Bytes, bool StateOnly = false)
    {
        public int Reserved;
    }

    internal readonly record struct FeedKey(bool Typed, string SourceId);

    internal sealed record QueuedFeedPublish(FeedKey Key, Func<CancellationToken, Task> Action, long Bytes, long Sequence)
    {
        public int Reserved;
    }
}
