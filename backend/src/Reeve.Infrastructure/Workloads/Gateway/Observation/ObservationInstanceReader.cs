using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed record ObservationReaderStatus(ObservationAvailability Availability, bool Complete,
    ObservationGapReason? OpenGapReason, ObservationCursor? Cursor, DateTimeOffset RedisTime,
    DateTimeOffset? IncompleteSince, long? PolledAt, ObservationPosition Applied);

internal enum ObservationDrainOutcome { Released, Reached }

internal enum ObservationRestoreOutcome { Restored, Failed, Suppressed }

internal readonly record struct ObservationReadRequest(Guid InstanceId, StreamId After, int Count, bool SkipRead = false)
;

internal readonly record struct ObservationRoundRead(IReadOnlyList<ObservationStreamEntry> Entries, Exception? Failure);

internal sealed class ObservationDrain
{
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _outcome;

    public Task Completed => _completed.Task;

    public ObservationDrainOutcome Outcome => (ObservationDrainOutcome)Volatile.Read(ref _outcome);

    internal void Finish(ObservationDrainOutcome outcome)
    {
        Interlocked.CompareExchange(ref _outcome, (int)outcome, (int)ObservationDrainOutcome.Released);
        _completed.TrySetResult();
    }
}

internal sealed partial class ObservationInstanceReader : IAsyncDisposable
{
    public static readonly TimeSpan HintInterval = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan MaxHintInterval = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan PresenceSampleInterval = TimeSpan.FromSeconds(1);

    private readonly Guid _instanceId;
    private readonly WorkloadInstanceRef _instance;
    private readonly IPluginDataFrameRouter _router;
    private readonly Guid _pluginInstanceId;
    private readonly long _incarnation;
    private readonly bool _restorable;
    private readonly RedisObservationStore _store;
    private readonly ObservationLocalSessions _localSessions;
    private readonly ObservationDispatchGate _gate;
    private readonly ObservationPresence _presence;
    private readonly ObservationChainFollower _follower;
    private readonly ObservationDeliveryQueue _queue;
    private readonly TimeSpan _notReplicatingAfter;
    private readonly TimeSpan _drainTimeout;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger _logger;

    private readonly Guid _holder = Guid.NewGuid();
    private int _disposed;
    private readonly Lock _drainLock = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _dispatch;

    private StreamId _position;
    private StreamId? _drainOpenId;
    private ObservationDrainWindow? _drainWindow;
    private ObservationDrain? _drained;
    private int _recoverNow;
    private int _ownerHole;
    private (StreamId At, long Generation)? _observerHole;
    private bool _overflowPending;

    private bool _started;
    private bool _pollFaulted;
    private bool _notReplicating;
    private bool _restarted;
    private bool _consumerFaulted;
    private long _consumerFaults;
    private DateTimeOffset _presenceCheckedAt;
    private DateTimeOffset? _mismatchSince;
    private DateTimeOffset _nextHintAt;
    private Task? _overrunRestore;
    private TimeSpan _hintInterval = HintInterval;
    private (Guid Session, long Q, StreamId ResumeId, bool Complete)? _restored;
    private ObservationCursor? _cursor;
    private (StreamId LastId, StreamId Position)? _caughtUp;
    private DateTimeOffset _redisTime;
    private DateTimeOffset? _incompleteSince;
    private long? _polledAt;
    private ObservationReaderStatus _status =
        new(ObservationAvailability.Unavailable, false, null, null, default, null, null, default);

    public ObservationInstanceReader(
        WorkloadInstanceRef instance,
        string localOpt,
        Guid pluginInstanceId,
        long incarnation,
        bool restorable,
        IPluginDataFrameRouter router,
        RedisObservationStore store,
        ObservationLocalSessions localSessions,
        ObservationDispatchGate gate,
        ObservationPresence presence,
        ObservationProcessBudget queueBudget,
        WorkloadObservationReplicationOptions options,
        TimeProvider time,
        ObservationMetrics metrics,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(options);
        _instanceId = instance.InstanceId;
        _instance = instance;
        _pluginInstanceId = pluginInstanceId;
        _incarnation = incarnation;
        _restorable = restorable;
        _router = router;
        _store = store;
        _localSessions = localSessions;
        _gate = gate;
        _presence = presence;
        _follower = new ObservationChainFollower(localOpt);
        _queue = new ObservationDeliveryQueue(options.ReaderQueueBytes, queueBudget);
        _notReplicatingAfter = options.NotReplicatingAfter;
        _drainTimeout = options.HandoverDrainTimeout;
        _time = time;
        _metrics = metrics;
        _logger = logger;
        _dispatch = Task.Run(() => DispatchLoopAsync(_stopping.Token), CancellationToken.None);
    }

    public StreamId Position
    {
        get { lock (_drainLock) return _position; }
    }

    internal static bool CanSkipStreamRead(ObservationCursor? previous, ObservationCursor? current, StreamId position,
        (StreamId LastId, StreamId Position)? caughtUp = null) =>
        previous is not null && current is not null
        && previous.SessionId == current.SessionId
        && previous.Generation == current.Generation
        && previous.OpenId == current.OpenId
        && (current.LastId == position || caughtUp == (current.LastId, position));

    public Guid InstanceId => _instanceId;

    public string WorkloadId => _instance.WorkloadId;

    public Guid CurrentSession => _follower.CurrentSession;

    public long LastQ => _follower.LastQ;

    internal ObservationPosition Applied => _queue.Applied;

    internal bool LossPending
    {
        get { lock (_drainLock) return _observerHole is not null || _overflowPending; }
    }

    public ObservationReaderStatus Status => Volatile.Read(ref _status);

    public bool Complete => Status.Complete;

    public ObservationAvailability Availability => Status.Availability;

    public ObservationCursor? LastCursor => Status.Cursor;

    public DateTimeOffset LastRedisTime => Status.RedisTime;

    internal ObservationGapReason? OpenGapReason => Status.OpenGapReason;

    public bool Restorable => _restorable;

    internal long ConsumerFaults => Interlocked.Read(ref _consumerFaults);

    internal int QueuedCount => _queue.Count;

    public ObservationDrain BeginDrain(StreamId openId, ObservationDrainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var drained = new ObservationDrain();
        ObservationDrain? superseded;
        lock (_drainLock)
        {
            superseded = _drained;
            _drainOpenId = openId;
            _drainWindow = window;
            _drained = drained;
            window.Bind(openId);
        }

        superseded?.Finish(ObservationDrainOutcome.Released);
        Interlocked.Exchange(ref _recoverNow, 1);
        TrySignalDrain();
        return drained;
    }

    public void EndDrain()
    {
        ObservationDrain? ending;
        lock (_drainLock)
        {
            ending = _drained;
            _drainOpenId = null;
            _drainWindow = null;
            _drained = null;
            if (ending is not null) ClearQueueLocked();
        }

        ending?.Finish(ObservationDrainOutcome.Released);
    }

    public void ReportOwnerHole()
    {
        Interlocked.Exchange(ref _ownerHole, 1);
        Interlocked.Exchange(ref _recoverNow, 1);
    }

    public async ValueTask<bool> PollAsync(ObservationCursor? cursor, DateTimeOffset redisTime, long polledAt, int count,
        CancellationToken ct)
    {
        var request = await PrepareAsync(cursor, redisTime, polledAt, count, ct).ConfigureAwait(false);
        IReadOnlyList<ObservationStreamEntry> entries;
        try
        {
            entries = request.SkipRead
                ? []
                : await _store.ReadEntriesAsync(request.InstanceId, request.After, request.Count, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pollFaulted = true;
            Publish();
            throw;
        }

        return await ApplyReadAsync(entries, count, ct).ConfigureAwait(false);
    }

    public async ValueTask<ObservationReadRequest> PrepareAsync(ObservationCursor? cursor, DateTimeOffset redisTime,
        long polledAt, int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var previousCursor = _cursor;
        _cursor = cursor;
        _redisTime = redisTime;
        _polledAt = polledAt;
        try
        {
            await EnsureStartedAsync(ct).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _ownerHole, 0) == 1) OpenReaderGap(ObservationGapReason.OwnerIncomplete);
            OpenObserverHole();
            SeedOpt(cursor);
            await DetectRestartAsync(cursor, ct).ConfigureAwait(false);
            await DetectOwnerNotReplicatingAsync(cursor, ct).ConfigureAwait(false);
            return new ObservationReadRequest(_instanceId, Position, count,
                CanSkipStreamRead(previousCursor, cursor, Position, _caughtUp));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pollFaulted = true;
            Publish();
            throw;
        }
    }

    public async ValueTask<bool> ApplyReadAsync(IReadOnlyList<ObservationStreamEntry> entries, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        try
        {
            var full = Apply(entries, count);
            _caughtUp = entries.Count == 0 && _cursor is { } read ? (read.LastId, Position) : null;
            await RecoverAsync(ct).ConfigureAwait(false);
            _pollFaulted = false;
            Publish();
            TrySignalDrain();
            return full;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pollFaulted = true;
            Publish();
            throw;
        }
    }

    internal void PollRoundFailed()
    {
        _caughtUp = null;
        _pollFaulted = true;
        Publish();
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, 1);
        _metrics.ForgetIncomplete(ObservationMetrics.ReplicaSide, _instanceId, _holder);
        await _stopping.CancelAsync().ConfigureAwait(false);
        var ended = await StopDispatchAsync().ConfigureAwait(false);
        EndDrain();
        _queue.Clear();
        if (ended) _stopping.Dispose();
    }

    private async Task<bool> StopDispatchAsync()
    {
        try
        {
            await _dispatch.WaitAsync(_drainTimeout, _time, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return _dispatch.IsCompleted;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("A plugin call for workload instance {InstanceId} did not return within {Timeout}; its " +
                               "observation reader stops without it", _instanceId, _drainTimeout);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The observation dispatch loop of workload instance {InstanceId} ended in a fault", _instanceId);
            return true;
        }
    }

    private async ValueTask EnsureStartedAsync(CancellationToken ct)
    {
        if (_started) return;
        var checkpoint = await ReadCheckpointAsync(ct).ConfigureAwait(false);
        _started = true;
        if (Suppressed())
        {
            if (checkpoint is { } held) AdoptWithoutRestore(held);
            OpenReaderGap(ObservationGapReason.ColdStart);
            return;
        }

        var outcome = checkpoint is null
            ? ObservationRestoreOutcome.Failed
            : await TryRestoreAsync(checkpoint, ct).ConfigureAwait(false);
        if (outcome == ObservationRestoreOutcome.Restored) return;
        if (outcome == ObservationRestoreOutcome.Suppressed) AdoptWithoutRestore(checkpoint!);
        OpenReaderGap(ObservationGapReason.ColdStart);
    }

    private void AdoptWithoutRestore(ObservationCheckpointRecord checkpoint)
    {
        _follower.Restore(checkpoint);
        SetPosition(_follower.Position);
        _queue.Cover(ReadPosition());
    }

    private async ValueTask<ObservationCheckpointRecord?> ReadCheckpointAsync(CancellationToken ct)
    {
        if (!_restorable) return null;
        return RecordAge(await _store.ReadCheckpointAsync(_instanceId, ct).ConfigureAwait(false));
    }

    private ObservationCheckpointRecord? RecordAge(ObservationCheckpointRecord? checkpoint)
    {
        if (checkpoint is { } record && _redisTime != default)
            _metrics.CheckpointRead(_instance.WorkloadId, _redisTime - record.At);
        return checkpoint;
    }

    private async ValueTask DetectRestartAsync(ObservationCursor? cursor, CancellationToken ct)
    {
        var position = Position;
        if (position == StreamId.Zero || await StreamHoldsAsync(cursor, position, ct).ConfigureAwait(false))
        {
            _restarted = false;
            return;
        }

        if (_restarted) return;
        _restarted = true;
        var checkpoint = await ReadCheckpointAsync(ct).ConfigureAwait(false);
        _restored = null;
        var ofThisSession = checkpoint is { } named && named.SessionId == _follower.CurrentSession;
        var restored = !ofThisSession && checkpoint is { } other && !Suppressed()
                       && await TryRestoreAsync(other, ct).ConfigureAwait(false) == ObservationRestoreOutcome.Restored;
        if (!restored)
        {
            _follower.Rewind(ofThisSession && checkpoint is { } here ? here.ResumeId : StreamId.Zero);
            SetPosition(_follower.Position);
        }

        _logger.LogWarning("Observations of workload instance {InstanceId} were read up to {Position}, which Redis no longer " +
                           "holds; reading resumes at {ResumeId}", _instanceId, position, Position);
        OpenReaderGap(ObservationGapReason.RedisRestarted);
    }

    private async ValueTask<bool> StreamHoldsAsync(ObservationCursor? cursor, StreamId position, CancellationToken ct)
    {
        if (cursor is null) return false;
        if (position <= cursor.LastId) return true;
        var (lastId, _) = await _store.ReadStreamEndAsync(_instanceId, ct).ConfigureAwait(false);
        return position <= lastId;
    }

    private async ValueTask DetectOwnerNotReplicatingAsync(ObservationCursor? cursor, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (now - _presenceCheckedAt < PresenceSampleInterval) return;
        _presenceCheckedAt = now;

        var presence = await _presence.GetAsync(_instanceId, ct).ConfigureAwait(false);
        if (presence is null || cursor?.SessionId == presence.SessionId)
        {
            _mismatchSince = null;
            _notReplicating = false;
            return;
        }

        _mismatchSince ??= now;
        if (now - _mismatchSince < _notReplicatingAfter || _notReplicating) return;
        _notReplicating = true;
        _logger.LogWarning("Workload instance {InstanceId} has a live session {SessionId} that never opened an observation " +
                           "chain; its owner is not replicating", _instanceId, presence.SessionId);
        OpenReaderGap(ObservationGapReason.NotReplicated);
    }

    private bool Apply(IReadOnlyList<ObservationStreamEntry> entries, int count)
    {
        foreach (var entry in entries)
        {
            var result = _follower.Apply(entry, (session, q) => _localSessions.Produced(_instanceId, session, q));
            SetPosition(_follower.Position);
            if (!Deliverable(entry.Id)) continue;
            if (result.Gap is { } gap) EnqueueGap(gap);
            if (result.Deliver is { } deliver && _follower.OptOk
                && _queue.TryEnqueue(deliver, ReadPosition()) is not ObservationEnqueueResult.Enqueued)
                _follower.OpenGap(ObservationGapReason.ReaderOverflow, deliver.Id);
        }

        _queue.Cover(ReadPosition());
        return entries.Count >= count;
    }

    private async ValueTask RecoverAsync(CancellationToken ct)
    {
        if (Suppressed()) return;
        if (_follower.OpenGapAt is not { } at)
        {
            _hintInterval = HintInterval;
            _nextHintAt = DateTimeOffset.MinValue;
            return;
        }

        if (!_restorable) return;
        if (Interlocked.Exchange(ref _recoverNow, 0) == 1) _nextHintAt = DateTimeOffset.MinValue;
        var now = _time.GetUtcNow();
        if (now < _nextHintAt) return;
        if (BoundLoadIsGone())
        {
            _nextHintAt = now + _hintInterval;
            return;
        }

        var checkpoint = RecordAge(await _store.ReadCheckpointAsync(_instanceId, ct).ConfigureAwait(false));
        var outcome = checkpoint is { } current && current.ResumeId >= at && !AlreadyRestored(current)
            ? await TryRestoreAsync(current, ct).ConfigureAwait(false)
            : ObservationRestoreOutcome.Failed;
        if (outcome == ObservationRestoreOutcome.Suppressed) return;
        if (outcome == ObservationRestoreOutcome.Restored && checkpoint!.Complete)
        {
            _hintInterval = HintInterval;
            _nextHintAt = DateTimeOffset.MinValue;
            return;
        }

        if (checkpoint is { } seen && AlreadyRestored(seen)) _hintInterval = Doubled(_hintInterval);
        await _store.RequestCheckpointAsync(_instanceId, HintInterval, ct).ConfigureAwait(false);
        _nextHintAt = _time.GetUtcNow() + _hintInterval;
    }

    private bool BoundLoadIsGone() =>
        _router.ResolvePluginIncarnation(_pluginInstanceId) is not { } loaded || loaded.Number != _incarnation;

    private async ValueTask<ObservationRestoreOutcome> TryRestoreAsync(ObservationCheckpointRecord checkpoint,
        CancellationToken ct)
    {
        if (!_restorable || Volatile.Read(ref _disposed) != 0) return ObservationRestoreOutcome.Suppressed;
        if (_overrunRestore is { IsCompleted: false }) return ObservationRestoreOutcome.Failed;
        var standing = _follower.OpenGapReason;
        try
        {
            var lease = await _gate.EnterAsync(_instanceId, _instance.WorkloadId, ct).ConfigureAwait(false);
            Task? overrunning = null;
            try
            {
                if (Suppressed()) return ObservationRestoreOutcome.Suppressed;
                var loaded = _router.ResolvePluginIncarnation(_pluginInstanceId);
                if (loaded is not { } current || current.Number != _incarnation
                    || PluginCapabilities.Of<IAdapterObservationCheckpointSource>(current.Plugin) is not { } checkpoints)
                    return ObservationRestoreOutcome.Suppressed;
                overrunning = await RestoreWithinBoundAsync(checkpoints, checkpoint, ct).ConfigureAwait(false);
                if (overrunning is not null)
                {
                    _overrunRestore = overrunning;
                    _logger.LogWarning("The plugin owning workload instance {InstanceId} did not restore an observation " +
                                       "checkpoint within {Timeout}; its gap stays open", _instanceId, _drainTimeout);
                    BackOffRecovery();
                    return ObservationRestoreOutcome.Failed;
                }

                // The gate is still held: a delivery waiting behind the restore must find the queue already cleared,
                // or it passes its generation check and lands on top of the state the plugin has just been given.
                _localSessions.Forget(_instanceId);
                _queue.ClearTo(new ObservationPosition(checkpoint.SessionId, checkpoint.Q));
                _follower.Restore(checkpoint);
                SetPosition(checkpoint.ResumeId);
                SeedOpt(_cursor);
                _restored = (checkpoint.SessionId, checkpoint.Q, checkpoint.ResumeId, checkpoint.Complete);
                if (!checkpoint.Complete) OpenReaderGap(standing ?? ObservationGapReason.ColdStart);
                return ObservationRestoreOutcome.Restored;
            }
            finally
            {
                if (overrunning is null) lease.Dispose();
                else _ = overrunning.ContinueWith(_ => lease.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCheckpointRestoreFailed(_logger, PluginFailureLevel(ex), ex, _instanceId);
            BackOffRecovery();
            return ObservationRestoreOutcome.Failed;
        }
    }

    private async ValueTask<Task?> RestoreWithinBoundAsync(IAdapterObservationCheckpointSource checkpoints,
        ObservationCheckpointRecord checkpoint, CancellationToken ct)
    {
        var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? restoring = null;
        try
        {
            restoring = checkpoints.RestoreCheckpointAsync(_instance, checkpoint.Json, bound.Token).AsTask();
            await restoring.WaitAsync(_drainTimeout, _time, ct).ConfigureAwait(false);
            bound.Dispose();
            return null;
        }
        catch (TimeoutException)
        {
            await bound.CancelAsync().ConfigureAwait(false);
            return restoring!.ContinueWith(_ => bound.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch
        {
            bound.Dispose();
            throw;
        }
    }

    private void BackOffRecovery()
    {
        _hintInterval = Doubled(_hintInterval);
        _nextHintAt = _time.GetUtcNow() + _hintInterval;
    }

    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var taken = await _queue.DequeueAsync(ct).ConfigureAwait(false);
                if (taken is not { } delivery) return;
                try
                {
                    await DeliverAsync(delivery, ct).ConfigureAwait(false);
                }
                finally
                {
                    _queue.Finished(delivery);
                    TrySignalDrain();
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Dispatching observations of workload instance {InstanceId} stopped; nothing more reaches " +
                                 "its plugin until the reader is replaced", _instanceId);
        }
    }

    private async Task DeliverAsync(ObservationDelivery delivery, CancellationToken ct)
    {
        try
        {
            using var lease = await _gate.EnterAsync(_instanceId, _instance.WorkloadId, ct).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0 || _queue.Generation != delivery.Generation) return;
            var loaded = _router.ResolvePluginIncarnation(_pluginInstanceId);
            if (loaded is not { } current || current.Number != _incarnation)
            {
                if (delivery.Entry is { } missed) RecordObserverHole(missed.Id, delivery.Generation, recover: false);
                return;
            }

            if (PluginCapabilities.Of<IAdapterObservationConsumer>(current.Plugin) is not { } consumer) return;
            if (delivery.Gap is { } reason)
                await consumer.OnObservationGapAsync(new AdapterObservationGap(_instance, reason), ct).ConfigureAwait(false);
            else if (delivery.Entry is { } entry)
                await consumer.ObserveAsync(Observation(entry), ct).ConfigureAwait(false);
            _consumerFaulted = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _consumerFaults);
            if (delivery.Entry is { } failed) RecordObserverHole(failed.Id, delivery.Generation);
            if (_consumerFaulted) return;
            _consumerFaulted = true;
            LogObservationApplyFailed(_logger, PluginFailureLevel(ex), ex, _instanceId);
        }
    }

    private static LogLevel PluginFailureLevel(Exception ex) =>
        PooledCallFailures.MetPoolAbsence(ex) ? LogLevel.Warning : LogLevel.Error;

    private void RecordObserverHole(StreamId at, long generation, bool recover = true)
    {
        lock (_drainLock)
            if (_observerHole is not { } held || held.Generation != generation || at < held.At)
                _observerHole = (at, generation);
        if (recover) Interlocked.Exchange(ref _recoverNow, 1);
    }

    private void ClearQueueLocked()
    {
        var (stranded, generation) = _queue.Clear();
        if (stranded) _overflowPending = true;
        if (_observerHole is { } held) _observerHole = (held.At, generation);
    }

    private void OpenObserverHole()
    {
        (StreamId At, long Generation)? hole;
        bool overflow;
        lock (_drainLock)
        {
            hole = _observerHole;
            overflow = _overflowPending;
            _observerHole = null;
            _overflowPending = false;
        }

        if (overflow) OpenReaderGap(ObservationGapReason.ReaderOverflow);
        if (hole is not { } failed || failed.Generation != _queue.Generation) return;
        _follower.OpenGap(ObservationGapReason.ObserverFailed, failed.At);
        ReportGap(ObservationGapReason.ObserverFailed, failed.At);
    }

    private ObservationPosition ReadPosition() => new(_follower.CurrentSession, _follower.LastQ);

    private AdapterObservation Observation(ObservationStreamEntry entry) =>
        new(_instance, entry.Session, entry.Q, entry.FrameKind, entry.PayloadJson ?? string.Empty, entry.MessageId,
            DateTimeOffset.FromUnixTimeMilliseconds(entry.ReceivedAtMs));

    private void SeedOpt(ObservationCursor? cursor)
    {
        if (cursor is null) return;
        var was = _follower.OptOk;
        _follower.SetOpt(cursor.Opt);
        if (was && !_follower.OptOk) ReportGap(ObservationGapReason.NotReplicated, Position);
    }

    private void OpenReaderGap(ObservationGapReason reason)
    {
        var at = Position;
        _follower.OpenGap(reason, at);
        ReportGap(reason, at);
    }

    private void ReportGap(ObservationGapReason reason, StreamId at)
    {
        if (Deliverable(at)) EnqueueGap(reason);
    }

    private void EnqueueGap(ObservationGapReason reason)
    {
        _metrics.Gap(_instance.WorkloadId, GapLabel(reason));
        _queue.EnqueueGap(reason);
    }

    private static string GapLabel(ObservationGapReason reason) => reason switch
    {
        ObservationGapReason.ColdStart => "cold-start",
        ObservationGapReason.SequenceJump => "sequence-jump",
        ObservationGapReason.TrimmedPast => "trimmed-past",
        ObservationGapReason.ChainBroken => "chain-broken",
        ObservationGapReason.SessionEndedUnclean => "session-ended-unclean",
        ObservationGapReason.EntryTooLarge => "entry-too-large",
        ObservationGapReason.WriterOverflow => "writer-overflow",
        ObservationGapReason.WriterPaused => "writer-paused",
        ObservationGapReason.ReaderOverflow => "reader-overflow",
        ObservationGapReason.RedisRestarted => "redis-restarted",
        ObservationGapReason.OwnerIncomplete => "owner-incomplete",
        ObservationGapReason.NotReplicated => "not-replicated",
        ObservationGapReason.ObserverFailed => "observer-failed",
        _ => "other",
    };

    private void Publish()
    {
        var replicated = _started && !_pollFaulted && !_notReplicating && _follower.OptOk;
        var applied = _queue.Applied;
        var holePending = LossPending;
        var complete = _follower.Complete && !holePending;
        _incompleteSince = complete ? null : _incompleteSince ?? _time.GetUtcNow();
        ReportIncomplete(!complete);
        if (replicated && _cursor?.HighWaterAt is { } at && _redisTime != default && at != default)
            _metrics.BehindOwner(_instance.WorkloadId, _redisTime - at);
        Volatile.Write(ref _status, new ObservationReaderStatus(
            replicated ? ObservationAvailability.Replicated : ObservationAvailability.Unavailable,
            complete, _follower.OpenGapReason, _cursor, _redisTime, _incompleteSince, _polledAt, applied));
    }

    private void ReportIncomplete(bool holedNow)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var reportable = holedNow && !Suppressed();
        _metrics.Incomplete(ObservationMetrics.ReplicaSide, _instanceId, _holder, _instance.WorkloadId, reportable);
        if (Volatile.Read(ref _disposed) != 0) _metrics.ForgetIncomplete(ObservationMetrics.ReplicaSide, _instanceId, _holder);
    }

    private bool AlreadyRestored(ObservationCheckpointRecord checkpoint) =>
        _restored == (checkpoint.SessionId, checkpoint.Q, checkpoint.ResumeId, checkpoint.Complete);

    private void SetPosition(StreamId position)
    {
        lock (_drainLock) _position = position;
    }

    private bool Deliverable(StreamId id)
    {
        lock (_drainLock)
        {
            if (DrainingLocked() && _drainOpenId is { } until) return id < until;
        }

        return _localSessions.MayDeliver(_instanceId);
    }

    private bool Suppressed()
    {
        lock (_drainLock)
        {
            if (DrainingLocked()) return false;
        }

        return !_localSessions.MayRestore(_instanceId);
    }

    private bool DrainingLocked() => _drainOpenId is not null && _drainWindow is { Released: false };

    private void TrySignalDrain()
    {
        ObservationDrain? drained;
        lock (_drainLock)
        {
            if (!DrainingLocked() || _drainOpenId is not { } until || _drained is null || _position < until) return;
            if (_queue.Outstanding > 0) return;
            drained = _drained;
        }

        drained.Finish(ObservationDrainOutcome.Reached);
    }

    private static TimeSpan Doubled(TimeSpan interval) =>
        interval >= MaxHintInterval / 2 ? MaxHintInterval : interval + interval;

    [LoggerMessage(Message = "The plugin owning workload instance {InstanceId} failed to restore an observation checkpoint; its gap stays open")]
    private static partial void LogCheckpointRestoreFailed(ILogger logger, LogLevel level, Exception exception, Guid instanceId);

    [LoggerMessage(Message = "The plugin owning workload instance {InstanceId} threw while applying a replicated observation; it was skipped, and this replica's view stays incomplete until a checkpoint holding it is restored")]
    private static partial void LogObservationApplyFailed(ILogger logger, LogLevel level, Exception exception, Guid instanceId);
}
