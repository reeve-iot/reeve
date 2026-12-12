using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public enum ObservationWriterState { Opening, Open, Paused, Superseding, Superseded, Closed, Faulted }

internal enum ObservationWriteError { Transient, OutOfMemory, AbortedTransaction }

internal sealed partial class ObservationSessionWriter : IAsyncDisposable
{
    public const string SupersededReason = "superseded by a newer session";

    public const string PendingPath = "pending";
    public const string NotCurrentPath = "not-current";
    public const string RegistrationPath = "registration";

    private const string PausedOom = ObservationMetrics.OomReason;
    private static readonly TimeSpan MaxOpenBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinWriteBackoff = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan MaxWriteBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    private readonly Guid _instanceId;
    private readonly string _workloadId;
    private readonly Guid _sessionId;
    private readonly ObservationOptIn _optIn;
    private readonly RedisObservationStore _store;
    private readonly ObservationShareProvider _shares;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly Func<CancellationToken, Task<bool>> _stillRegistered;
    private readonly Func<string, Task> _closeConnection;
    private readonly TimeProvider _time;
    private readonly IObservationAppendHints _hints;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger _logger;
    private readonly long _registeredAt;

    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly TaskCompletionSource<ObservationOpen?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _openFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reopened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private ObservationWriterState _state = ObservationWriterState.Opening;
    private int _reached = Bit(ObservationWriterState.Opening);
    private TaskCompletionSource _stateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _run;
    private int _connectionClosing;
    private long _heartbeats;

    private bool _pendingRecorded;

    private long? _generation;
    private long _lastLiveness;
    private bool _reportedPaused;
    private long? _lastRegistration;
    private bool _paused;
    private TimeSpan _oomDelay;
    private long _pausedAt;
    private TimeSpan _writeBackoff;
    private long _writeFailedAt;

    private bool _trimDue = true;

    private string? _nonce;
    private string? _nextNonce;
    private bool _rearmDue;

    private long _pausedSince;

    public ObservationSessionWriter(Guid instanceId, string workloadId, Guid sessionId, ObservationOptIn optIn,
        RedisObservationStore store, ObservationShareProvider shares, ObservationWriteQueue queue,
        WorkloadObservationReplicationOptions options, Func<CancellationToken, Task<bool>> stillRegistered,
        Func<string, Task> closeConnection, TimeProvider time, long registeredAtTimestamp, long? reservedGeneration,
        IObservationAppendHints hints, ObservationMetrics metrics, ILogger logger)
    {
        _instanceId = instanceId;
        _workloadId = workloadId ?? string.Empty;
        _sessionId = sessionId;
        _optIn = optIn;
        _store = store;
        _shares = shares;
        Queue = queue;
        _options = options;
        _stillRegistered = stillRegistered;
        _closeConnection = closeConnection;
        _time = time;
        _hints = hints;
        _metrics = metrics;
        _logger = logger;
        _registeredAt = registeredAtTimestamp;
        _generation = reservedGeneration;
    }

    public ObservationWriteQueue Queue { get; }

    public Task<ObservationOpen?> Opened => _opened.Task;

    public ObservationOpenSignal OpenSignal => new(_opened.Task, _openFailed.Task, _reopened.Task);

    public ObservationWriterState State
    {
        get { lock (_lock) return _state; }
    }

    internal long Heartbeats => Interlocked.Read(ref _heartbeats);

    public TimeSpan? PausedFor =>
        Interlocked.Read(ref _pausedSince) is var since && since != 0 ? _time.GetElapsedTime(since) : null;

    public long Assign(string kind, string messageId, long receivedAtMs, byte[] payload) =>
        Queue.Assign(kind, messageId, receivedAtMs, payload);

    public long Assign<TState>(string kind, string messageId, long receivedAtMs, int payloadBytes, TState state,
        Func<TState, byte[]> materialise) =>
        Queue.Assign(kind, messageId, receivedAtMs, payloadBytes, state, materialise);

    public void Completed(long q) => Queue.Complete(q);

    public void Dropped(long q) => Queue.Dropped(q);

    public void ReleaseAll() => Queue.ReleaseAll();

    public (long Q, StreamId? ResumeId) CheckpointPosition() => Queue.CheckpointPosition();

    public async Task WaitForStateAsync(ObservationWriterState state, CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if ((_reached & Bit(state)) != 0) return;
                changed = _stateChanged.Task;
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal bool HasBeenIn(ObservationWriterState state)
    {
        lock (_lock) return (_reached & Bit(state)) != 0;
    }

    public Task RunAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_run is not null) throw new InvalidOperationException("The observation writer is already running.");
            _run = RunCoreAsync(ct);
            return _run;
        }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        Queue.ReleaseAll();
        try
        {
            await _io.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (State is not (ObservationWriterState.Superseded or ObservationWriterState.Closed))
                    await FlushLockedAsync(ct).ConfigureAwait(false);
                var status = await CloseChainLockedAsync(ct).ConfigureAwait(false);
                await WithdrawPendingLockedAsync(ct).ConfigureAwait(false);
                LogSessionClosed(_logger, _sessionId, _instanceId, Queue.AssignedQ, status);
            }
            finally
            {
                _io.Release();
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            LogSessionCloseCancelled(_logger, ex, _sessionId, _instanceId);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Closing observation session {SessionId} of {InstanceId} failed", _sessionId, _instanceId);
            return;
        }

        MarkClosed();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _opened.TrySetResult(null);
        Task? run;
        lock (_lock) run = _run;
        if (run is not null) await run.ConfigureAwait(false);
        ReportResumed();
        _metrics.ForgetMeasured(_instanceId, _sessionId);
        Queue.Dispose();
    }

    internal static ObservationWriteError ClassifyWriteError(Exception ex) => ex switch
    {
        RedisServerException s when s.Message.StartsWith("OOM", StringComparison.Ordinal) => ObservationWriteError.OutOfMemory,
        RedisServerException s when s.Message.StartsWith("EXECABORT", StringComparison.Ordinal) => ObservationWriteError.AbortedTransaction,
        _ => ObservationWriteError.Transient,
    };

    private async Task RunCoreAsync(CancellationToken ct)
    {
        using var pump = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = pump.Token;
        try
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (await OpenLoopAsync(force: false, token).ConfigureAwait(false) && !_optIn.IsOff)
                await PumpAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Observation writer for session {SessionId} of {InstanceId} failed", _sessionId, _instanceId);
            SetState(ObservationWriterState.Faulted);
        }
        finally
        {
            _opened.TrySetResult(null);
        }
    }

    private async Task<bool> OpenLoopAsync(bool force, CancellationToken ct)
    {
        SetState(ObservationWriterState.Opening);
        var nonce = ObservationTransactions.NewNonce();
        var backoff = TimeSpan.FromMilliseconds(_options.OpenRetryMilliseconds);
        while (true)
        {
            if (!_optIn.IsOff) await RegisterIfDueAsync(ct).ConfigureAwait(false);
            if (_generation is null && !await ReserveAsync(ct).ConfigureAwait(false))
            {
                _openFailed.TrySetResult();
                await Task.Delay(backoff, _time, ct).ConfigureAwait(false);
                backoff = Min(backoff * 2, MaxOpenBackoff);
                continue;
            }

            var registered = await RegisteredAsync("registration check before open", ct).ConfigureAwait(false);
            if (registered is false)
            {
                await WithdrawPendingAsync(ct).ConfigureAwait(false);
                StopSuperseded(RegistrationPath);
                return false;
            }

            if (registered is null)
            {
                await Task.Delay(backoff, _time, ct).ConfigureAwait(false);
                backoff = Min(backoff * 2, MaxOpenBackoff);
                continue;
            }

            var forced = force || _time.GetElapsedTime(_registeredAt) >= _options.HandoverGrace;
            var opened = await TryOpenOnceAsync(forced, nonce, ct).ConfigureAwait(false);
            if (opened is not { } result)
            {
                await Task.Delay(backoff, _time, ct).ConfigureAwait(false);
                backoff = Min(backoff * 2, MaxOpenBackoff);
                continue;
            }

            _generation = result.Generation;
            switch (await HandleOpenResultAsync(result, forced, ct).ConfigureAwait(false))
            {
                case OpenLoopStep.Opened:
                    return true;
                case OpenLoopStep.Waited:
                    backoff = TimeSpan.FromMilliseconds(_options.OpenRetryMilliseconds);
                    continue;
                default:
                    return false;
            }
        }
    }

    private enum OpenLoopStep
    {
        Opened,
        Waited,
        Superseded,
    }

    private async Task<ObservationOpenResult?> TryOpenOnceAsync(bool forced, string nonce, CancellationToken ct)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _pendingRecorded = true;
            var reply = await _store.OpenAsync(_instanceId, _sessionId, _generation, _optIn.Opt, forced, nonce, ct)
                .ConfigureAwait(false);
            if (reply.Status == ObservationOpenStatus.Opened)
            {
                Queue.ForgetAppendedIds();
                (_nonce, _nextNonce, _rearmDue) = (reply.Nonce, null, false);
            }

            _pendingRecorded = reply.Status == ObservationOpenStatus.Wait;
            return reply;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogStoreFailure(ex, "open");
            _openFailed.TrySetResult();
            return null;
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task<OpenLoopStep> HandleOpenResultAsync(ObservationOpenResult result, bool forced, CancellationToken ct)
    {
        switch (result.Status)
        {
            case ObservationOpenStatus.Opened:
                if (!_opened.TrySetResult(new ObservationOpen(result.OpenId, result.PriorClosed))) _reopened.TrySetResult();
                _reportedPaused = false;
                LogSessionOpened(_logger, _sessionId, _instanceId, result.OpenId, forced);
                SetState(_paused ? ObservationWriterState.Paused : ObservationWriterState.Open);
                return OpenLoopStep.Opened;
            case ObservationOpenStatus.Wait:
                await Task.Delay(TimeSpan.FromMilliseconds(_options.OpenRetryMilliseconds), _time, ct).ConfigureAwait(false);
                return OpenLoopStep.Waited;
            default:
                StopSuperseded(RegistrationPath);
                return OpenLoopStep.Superseded;
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        var heartbeatInterval = TimeSpan.FromMilliseconds(_options.HeartbeatIntervalMilliseconds);
        _lastLiveness = _time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await RegisterIfDueAsync(ct).ConfigureAwait(false);

            var untilHeartbeat = heartbeatInterval - _time.GetElapsedTime(_lastLiveness);
            if (untilHeartbeat < Tick)
            {
                _lastLiveness = _time.GetTimestamp();
                if (!await HeartbeatAsync(ct).ConfigureAwait(false)) return;
                continue;
            }

            var blocked = _writeBackoff - _time.GetElapsedTime(_writeFailedAt);
            if (_paused) blocked = Max(blocked, _oomDelay - _time.GetElapsedTime(_pausedAt));
            if (blocked >= Tick)
            {
                await Task.Delay(WholeMilliseconds(Min(blocked, untilHeartbeat)), _time, ct).ConfigureAwait(false);
                continue;
            }

            if (!_paused && !await BatchReadyAsync(untilHeartbeat, ct).ConfigureAwait(false)) continue;
            if (!await AppendAsync(ct).ConfigureAwait(false)) return;
        }
    }

    private async Task<bool> BatchReadyAsync(TimeSpan untilHeartbeat, CancellationToken ct)
    {
        if (Queue.Count == 0)
        {
            await WaitAsync(Queue.WhenReady(1, 1), untilHeartbeat, ct).ConfigureAwait(false);
            if (Queue.Count == 0) return false;
        }

        var share = await _shares.GetShareAsync(ct).ConfigureAwait(false);
        var ready = Queue.WhenReady(_options.MaxBatchEntries, ObservationBudget.BatchLimit(_options, share));
        await WaitAsync(ready, TimeSpan.FromMilliseconds(_options.BatchIntervalMilliseconds), ct).ConfigureAwait(false);
        return true;
    }

    private async Task WaitAsync(Task signal, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout < Tick) return;
        var signalledBeforeWaiting = signal.IsCompleted;
        if (signalledBeforeWaiting && Queue.Count > 0) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(WholeMilliseconds(timeout), _time, wait.Token);
        await Task.WhenAny(signalledBeforeWaiting ? delay : signal, delay).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private async Task<bool> AppendAsync(CancellationToken ct)
    {
        var share = await _shares.GetShareAsync(ct).ConfigureAwait(false);
        var taken = Queue.Peek(_options.MaxBatchEntries, ObservationBudget.BatchLimit(_options, share));
        if (taken.Count == 0 && !_paused) return true;

        var startedAt = _time.GetTimestamp();
        if (await TryAppendLockedAsync(taken, share, ct).ConfigureAwait(false) is not { } result) return true;

        _writeBackoff = TimeSpan.Zero;
        switch (result.Status)
        {
            case ObservationWriteStatus.Ok:
                RecordAppended(taken, result.MeasuredBytes, share);
                if (taken.Count > 0) _hints.Appended(_instanceId, _workloadId);
                if (_paused) Resume();
                if (_reportedPaused == _paused) _lastLiveness = startedAt;
                return !result.Pending || BeginSupersede(ct);
            case ObservationWriteStatus.NotCurrent:
                return await ReopenAsync(ct).ConfigureAwait(false);
            default:
                return StopClosed();
        }
    }

    private async Task<ObservationAppendResult?> TryAppendLockedAsync(
        IReadOnlyList<ObservationEntry> taken, long share, CancellationToken ct)
    {
        ObservationAppendResult result;
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var limited = WithinEntryLimit(taken, share);
            _trimDue = true;
            if (await PermitWriteLockedAsync(ct).ConfigureAwait(false) is { } blocked)
                result = new ObservationAppendResult(blocked, null, 0, false, null, []);
            else
            {
                result = await _store.AppendAsync(_instanceId, _sessionId, limited, Queue.AssignedQ, share, _nonce!, ct)
                    .ConfigureAwait(false);
                if (result.Status == ObservationWriteStatus.Ok)
                {
                    _trimDue = false;
                    RecordPublishDelay(limited);
                    Queue.Acknowledge(taken, result.Ids);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            MarkAmbiguous();
            throw;
        }
        catch (ObservationStoreCorruptionException ex)
        {
            if (ex.Committed) Queue.Acknowledge(taken, []);
            _logger.LogWarning(ex, "Observation append for session {SessionId} of {InstanceId} found a corrupt cursor; repairing " +
                                   "(batch of {Count} lost: {Lost})", _sessionId, _instanceId, taken.Count, ex.Committed);
            DelayWrites();
            await RepairLockedAsync(ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            if (IsAmbiguousWrite(ex)) MarkAmbiguous();
            if (await ClassifyLockedAsync(ex, ct).ConfigureAwait(false) == ObservationWriteError.OutOfMemory) EnterPause(ex);
            else BackOff(ex, "append");
            return null;
        }
        finally
        {
            _io.Release();
        }

        return result;
    }

    private async Task<bool> HeartbeatAsync(CancellationToken ct)
    {
        var share = await _shares.GetShareAsync(ct).ConfigureAwait(false);
        var paused = _paused;
        ObservationHeartbeatResult result;
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _heartbeats);
            if (await PermitWriteLockedAsync(ct).ConfigureAwait(false) is { } blocked)
                result = new ObservationHeartbeatResult(blocked, null, null, false);
            else
            {
                result = await _store.HeartbeatAsync(_instanceId, _sessionId, Queue.AssignedQ, paused ? PausedOom : null, share,
                    _nonce!, _trimDue, ct).ConfigureAwait(false);
                if (result.Status == ObservationWriteStatus.Ok)
                {
                    _reportedPaused = paused;
                    _trimDue = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            MarkAmbiguous();
            throw;
        }
        catch (Exception ex)
        {
            if (IsAmbiguousWrite(ex)) MarkAmbiguous();
            LogHeartbeatFailed(_logger, ex, _sessionId, _instanceId, _paused);
            return true;
        }
        finally
        {
            _io.Release();
        }

        if (result.Status == ObservationWriteStatus.Ok && result.MeasuredBytes is { } bytes)
            _metrics.Measured(_instanceId, _sessionId, _workloadId, bytes, share);
        return result.Status switch
        {
            ObservationWriteStatus.Ok => !result.Pending || BeginSupersede(ct),
            ObservationWriteStatus.NotCurrent => await ReopenAsync(ct).ConfigureAwait(false),
            _ => StopClosed(),
        };
    }

    private async Task<bool> ReopenAsync(CancellationToken ct)
    {
        var registered = await RegisteredAsync("registration check", ct).ConfigureAwait(false);
        if (registered is null)
        {
            DelayWrites();
            return true;
        }

        if (registered is false)
        {
            StopSuperseded(NotCurrentPath);
            return false;
        }

        _logger.LogWarning("Observation session {SessionId} of {InstanceId} is no longer current in Redis but still registered; " +
                           "re-opening", _sessionId, _instanceId);
        return await OpenLoopAsync(force: true, ct).ConfigureAwait(false);
    }

    private bool BeginSupersede(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _logger.LogWarning("A newer session is waiting for instance {InstanceId}; closing the connection of observation session " +
                           "{SessionId}", _instanceId, _sessionId);
        _metrics.SupersededClose(_workloadId, PendingPath);
        SetState(ObservationWriterState.Superseding);
        CloseConnection();
        return false;
    }

    private void StopSuperseded(string path)
    {
        _metrics.SupersededClose(_workloadId, path);
        SetState(ObservationWriterState.Superseded);
        _logger.LogWarning("Observation session {SessionId} of {InstanceId} was superseded; closing the connection",
            _sessionId, _instanceId);
        CloseConnection();
    }

    private void CloseConnection()
    {
        if (Interlocked.Exchange(ref _connectionClosing, 1) != 0) return;
        _ = Task.Run(CloseConnectionAsync, CancellationToken.None);
    }

    private async Task CloseConnectionAsync()
    {
        try
        {
            await _closeConnection(SupersededReason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Closing the connection of superseded session {SessionId} failed", _sessionId);
        }
    }

    private bool StopClosed()
    {
        _logger.LogWarning("Observation session {SessionId} of {InstanceId} was closed by someone else; stopping", _sessionId,
            _instanceId);
        SetState(ObservationWriterState.Closed);
        return false;
    }

    private async Task FlushLockedAsync(CancellationToken ct)
    {
        if (_options.CloseFlushMilliseconds <= 0 || Queue.Count == 0) return;
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(_options.CloseFlushMilliseconds), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var repaired = false;
        try
        {
            while (Queue.Count > 0)
            {
                var step = await FlushBatchAsync(repaired, linked.Token).ConfigureAwait(false);
                if (step == FlushStep.Stop) return;
                if (step == FlushStep.Repaired) repaired = true;
            }
        }
        catch (Exception ex)
        {
            if (IsAmbiguousWrite(ex)) MarkAmbiguous();
            if (ct.IsCancellationRequested) throw;
            LogFlushStopped(_logger, ex, _sessionId, _instanceId, Queue.Count);
        }
    }

    private enum FlushStep
    {
        Appended,
        Repaired,
        Stop,
    }

    private async Task<FlushStep> FlushBatchAsync(bool repaired, CancellationToken token)
    {
        var share = await _shares.GetShareAsync(token).ConfigureAwait(false);
        var taken = Queue.Peek(_options.MaxBatchEntries, ObservationBudget.BatchLimit(_options, share));
        var limited = WithinEntryLimit(taken, share);
        ObservationAppendResult result;
        try
        {
            if (await PermitWriteLockedAsync(token).ConfigureAwait(false) is not null) return FlushStep.Stop;
            result = await _store.AppendAsync(_instanceId, _sessionId, limited, Queue.AssignedQ,
                share, _nonce!, token).ConfigureAwait(false);
        }
        catch (ObservationStoreCorruptionException ex) when (!repaired)
        {
            if (ex.Committed) Queue.Acknowledge(taken, []);
            LogStoreFailure(ex, "close flush");
            await _store.RepairAsync(_instanceId, token).ConfigureAwait(false);
            return FlushStep.Repaired;
        }

        if (result.Status != ObservationWriteStatus.Ok) return FlushStep.Stop;
        RecordPublishDelay(limited);
        Queue.Acknowledge(taken, result.Ids);
        if (taken.Count > 0) _hints.Appended(_instanceId, _workloadId);
        return FlushStep.Appended;
    }

    internal static bool IsAmbiguousWrite(Exception ex) => ex is not (ObservationStoreCorruptionException or RedisServerException);

    private void MarkAmbiguous()
    {
        _rearmDue = true;
        _nextNonce ??= ObservationTransactions.NewNonce();
    }

    private async Task<ObservationWriteStatus?> PermitWriteLockedAsync(CancellationToken ct)
    {
        if (_nonce is null) return ObservationWriteStatus.Closed;
        if (!_rearmDue) return null;
        var status = await _store.RearmAsync(_instanceId, _sessionId, _nonce, _nextNonce!, ct).ConfigureAwait(false);
        if (status != ObservationWriteStatus.Ok) return status;
        (_nonce, _nextNonce, _rearmDue) = (_nextNonce, null, false);
        return null;
    }

    private void RecordPublishDelay(IReadOnlyList<ObservationEntry> taken)
    {
        if (string.IsNullOrEmpty(_workloadId)) return;
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var entry in taken)
            if (entry.Drop == ObservationDrop.None)
                _metrics.PublishDelay(_workloadId, TimeSpan.FromMilliseconds(Math.Max(0, nowMs - entry.ReceivedAtMs)));
    }

    private async Task<ObservationWriteStatus> CloseChainLockedAsync(CancellationToken ct)
    {
        try
        {
            return await _store.CloseAsync(_instanceId, _sessionId, Queue.AssignedQ, ct).ConfigureAwait(false);
        }
        catch (ObservationStoreCorruptionException ex)
        {
            LogStoreFailure(ex, "close");
            await _store.RepairAsync(_instanceId, ct).ConfigureAwait(false);
            return await _store.CloseAsync(_instanceId, _sessionId, Queue.AssignedQ, ct).ConfigureAwait(false);
        }
    }

    private async Task<ObservationWriteError> ClassifyLockedAsync(Exception ex, CancellationToken ct)
    {
        var error = ClassifyWriteError(ex);
        if (error != ObservationWriteError.AbortedTransaction) return error;
        try
        {
            await _store.ProbeWriteAsync(_instanceId, ct).ConfigureAwait(false);
            return ObservationWriteError.Transient;
        }
        catch (Exception probe) when (probe is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogAbortProbeFailed(_logger, probe, _instanceId);
            return ClassifyWriteError(probe) == ObservationWriteError.OutOfMemory
                ? ObservationWriteError.OutOfMemory
                : ObservationWriteError.Transient;
        }
    }

    private IReadOnlyList<ObservationEntry> WithinEntryLimit(IReadOnlyList<ObservationEntry> taken, long share)
    {
        List<ObservationEntry>? replaced = null;
        for (var i = 0; i < taken.Count; i++)
        {
            var entry = taken[i];
            if (entry.Drop != ObservationDrop.None || entry.Payload is not { } payload) continue;
            if (payload.Length <= ObservationBudget.EntryLimit(_options, share, entry.Kind == ObservationOptIn.SnapshotKind)) continue;
            replaced ??= [.. taken];
            replaced[i] = entry with { Drop = ObservationDrop.TooLarge, Payload = null };
        }
        return replaced ?? taken;
    }

    private async Task<bool?> RegisteredAsync(string operation, CancellationToken ct)
    {
        try
        {
            return await _stillRegistered(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogStoreFailure(ex, operation);
            return null;
        }
    }

    private async Task<bool> ReserveAsync(CancellationToken ct)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _generation = await _store.ReserveGenerationAsync(_instanceId, _sessionId, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogStoreFailure(ex, "reservation");
            return false;
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task WithdrawPendingAsync(CancellationToken ct)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WithdrawPendingLockedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogStoreFailure(ex, "pending withdrawal");
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task WithdrawPendingLockedAsync(CancellationToken ct)
    {
        if (!_pendingRecorded) return;
        await _store.WithdrawPendingAsync(_instanceId, _sessionId, ct).ConfigureAwait(false);
        _pendingRecorded = false;
    }

    private async Task RegisterIfDueAsync(CancellationToken ct)
    {
        if (_lastRegistration is { } at && _time.GetElapsedTime(at).TotalSeconds < _options.InstanceRegistrationSeconds) return;
        _lastRegistration = _time.GetTimestamp();
        try
        {
            await _store.RegisterInstanceAsync(_instanceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogRegistrationFailed(_logger, ex, _instanceId);
        }
    }

    private async Task RepairLockedAsync(CancellationToken ct)
    {
        try
        {
            await _store.RepairAsync(_instanceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogStoreFailure(ex, "repair");
        }
    }

    private void EnterPause(Exception ex)
    {
        _pausedAt = _time.GetTimestamp();
        if (_paused)
        {
            _oomDelay = Min(_oomDelay * 2, TimeSpan.FromSeconds(_options.OomRetryMaxSeconds));
            LogRedisRefusesWrites(_logger, ex, _instanceId, _oomDelay);
            return;
        }

        _paused = true;
        _oomDelay = TimeSpan.FromSeconds(_options.OomRetryMinSeconds);
        if (Interlocked.Exchange(ref _pausedSince, _pausedAt) == 0) _metrics.WriterPaused(PausedOom, paused: true);
        Queue.Pause(ObservationDrop.Paused);
        SetState(ObservationWriterState.Paused);
        _logger.LogWarning(ex, "Redis refused observation writes for session {SessionId} of {InstanceId}; pausing and retrying " +
                               "in {Delay}", _sessionId, _instanceId, _oomDelay);
    }

    private void Resume()
    {
        _paused = false;
        _oomDelay = TimeSpan.Zero;
        ReportResumed();
        Queue.Resume();
        SetState(ObservationWriterState.Open);
        LogWritesResumed(_logger, _sessionId, _instanceId);
    }

    private void BackOff(Exception ex, string operation)
    {
        DelayWrites();
        LogStoreFailure(ex, operation);
    }

    private void DelayWrites()
    {
        _writeBackoff = _writeBackoff == TimeSpan.Zero ? MinWriteBackoff : Min(_writeBackoff * 2, MaxWriteBackoff);
        _writeFailedAt = _time.GetTimestamp();
    }

    private void LogStoreFailure(Exception ex, string operation)
    {
        if (ex is ObservationStoreCorruptionException)
            _logger.LogWarning(ex, "Observation {Operation} for session {SessionId} of {InstanceId} found a corrupt cursor",
                operation, _sessionId, _instanceId);
        else
            LogOperationFailedBackingOff(_logger, ex, operation, _sessionId, _instanceId);
    }

    private void SetState(ObservationWriterState state) => Transition(_ => state);

    private void MarkClosed() =>
        Transition(current => current == ObservationWriterState.Superseding ? ObservationWriterState.Superseded : ObservationWriterState.Closed);

    private void Transition(Func<ObservationWriterState, ObservationWriterState> next)
    {
        TaskCompletionSource changed;
        ObservationWriterState state;
        lock (_lock)
        {
            if (_state is ObservationWriterState.Superseded or ObservationWriterState.Closed) return;
            state = next(_state);
            if (state == _state) return;
            _state = state;
            _reached |= Bit(state);
            changed = _stateChanged;
            _stateChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (state is ObservationWriterState.Superseded or ObservationWriterState.Closed or ObservationWriterState.Faulted)
        {
            ReportResumed();
            _metrics.ForgetMeasured(_instanceId, _sessionId);
            Queue.Dispose();
        }
        changed.TrySetResult();
    }

    private void RecordAppended(IReadOnlyList<ObservationEntry> taken, long measuredBytes, long share)
    {
        foreach (var entry in taken) _metrics.Appended(_workloadId, entry.Kind);
        _metrics.Measured(_instanceId, _sessionId, _workloadId, measuredBytes, share);
    }

    private void ReportResumed()
    {
        if (Interlocked.Exchange(ref _pausedSince, 0) != 0) _metrics.WriterPaused(PausedOom, paused: false);
    }

    private static int Bit(ObservationWriterState state) => 1 << (int)state;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan WholeMilliseconds(TimeSpan wait) =>
        TimeSpan.FromTicks((wait.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond);

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closed observation session {SessionId} of {InstanceId} at q {AssignedQ}: {Status}")]
    private static partial void LogSessionClosed(ILogger logger, Guid sessionId, Guid instanceId, long assignedQ, ObservationWriteStatus status);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing observation session {SessionId} of {InstanceId} was cancelled")]
    private static partial void LogSessionCloseCancelled(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Opened observation session {SessionId} of {InstanceId} at {OpenId} (forced: {Forced})")]
    private static partial void LogSessionOpened(ILogger logger, Guid sessionId, Guid instanceId, StreamId openId, bool forced);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Observation heartbeat for session {SessionId} of {InstanceId} failed (paused: {Paused})")]
    private static partial void LogHeartbeatFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId, bool paused);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Flushing observation session {SessionId} of {InstanceId} stopped with {Count} queued")]
    private static partial void LogFlushStopped(ILogger logger, Exception exception, Guid sessionId, Guid instanceId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Probing why Redis aborted an observation write for {InstanceId} failed")]
    private static partial void LogAbortProbeFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Registering observation instance {InstanceId} failed; retrying next interval")]
    private static partial void LogRegistrationFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Redis still refuses observation writes for {InstanceId}; retrying in {Delay}")]
    private static partial void LogRedisRefusesWrites(ILogger logger, Exception exception, Guid instanceId, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Observation writes for session {SessionId} of {InstanceId} resumed")]
    private static partial void LogWritesResumed(ILogger logger, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Observation {Operation} for session {SessionId} of {InstanceId} failed; backing off")]
    private static partial void LogOperationFailedBackingOff(ILogger logger, Exception exception, string operation, Guid sessionId, Guid instanceId);
}
