using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal readonly record struct ObservationOpen(StreamId OpenId, bool PriorClosed);

internal readonly record struct ObservationOpenSignal(Task<ObservationOpen?> Opened, Task Failed, Task Reopened);

internal interface IObservationReaders
{
    ObservationInstanceReader? Find(Guid instanceId);

    Task RefreshNowAsync(CancellationToken ct);

    Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct);
}

internal sealed class ObservationHandover : IDisposable
{
    internal static readonly TimeSpan PollNudge = TimeSpan.FromMilliseconds(20);

    public const string CleanOutcome = "clean";
    public const string ForcedOutcome = "forced";
    public const string BufferFullOutcome = "buffer-full";
    public const string TimeoutOutcome = "timeout";
    public const string RedisErrorOutcome = "redis-error";

    private readonly Guid _instanceId;
    private readonly Guid _sessionId;
    private readonly WorkloadInstanceRef _instance;
    private readonly long _incarnation;
    private readonly IObservationOptInResolver _optIns;
    private readonly ObservationCheckpointer? _checkpoints;
    private readonly ObservationDispatchGate _gate;
    private readonly ObservationLocalSessions _localSessions;
    private readonly IObservationReaders _readers;
    private readonly ObservationOpenSignal _open;
    private readonly ObservationDrainWindow _window;
    private readonly long _registeredAt;
    private readonly long _capacityBytes;
    private readonly TimeSpan _drainTimeout;
    private readonly ObservationProcessBudget _budget;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger _logger;

    private readonly Lock _lock = new();
    private readonly Queue<Buffered> _buffer = new();
    private readonly CancellationTokenSource _early = new();
    private readonly TaskCompletionSource<long> _flushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _bytes;
    private Task? _reporting;
    private bool _released;

    private bool _openUnreachable;
    private int _ownerComplete;
    private int _settled;
    private int _disposed;

    public ObservationHandover(
        Guid sessionId,
        ObservationConsumerTarget target,
        IObservationOptInResolver optIns,
        ObservationCheckpointer? checkpoints,
        ObservationDispatchGate gate,
        ObservationLocalSessions localSessions,
        IObservationReaders readers,
        ObservationOpenSignal open,
        long registeredAtTimestamp,
        ObservationProcessBudget budget,
        WorkloadObservationReplicationOptions options,
        TimeProvider time,
        ObservationMetrics metrics,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _instanceId = target.Instance.InstanceId;
        _sessionId = sessionId;
        _instance = target.Instance;
        _incarnation = target.Incarnation;
        _optIns = optIns;
        _checkpoints = checkpoints;
        checkpoints?.AwaitingHandover();
        _gate = gate;
        _localSessions = localSessions;
        _readers = readers;
        _open = open;
        _registeredAt = registeredAtTimestamp;
        _window = localSessions.OpenDrainWindow(_instanceId, sessionId);
        _capacityBytes = options.HandoverBufferBytes;
        _drainTimeout = options.HandoverDrainTimeout;
        _budget = budget;
        _time = time;
        _metrics = metrics;
        _logger = logger;
    }

    internal long BufferedBytes
    {
        get { lock (_lock) return _bytes; }
    }

    internal int BufferedCount
    {
        get { lock (_lock) return _buffer.Count; }
    }

    internal bool Released
    {
        get { lock (_lock) return _released; }
    }

    internal bool OwnerComplete => Volatile.Read(ref _ownerComplete) != 0;

    internal bool Settled => Volatile.Read(ref _settled) != 0;

    public async ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Type is not (SessionFrameType.Snapshot or SessionFrameType.Data)) return false;

        bool full;
        lock (_lock)
        {
            if (!_released && TryReserveLocked(Cost(envelope)) is { } cost)
            {
                _buffer.Enqueue(new Buffered(dispatch, q, cost));
                return true;
            }

            full = !_released;
        }

        if (full) await ReleaseFullAsync().ConfigureAwait(false);
        await _flushed.Task.ConfigureAwait(false);
        return false;
    }

    private async Task ReleaseFullAsync()
    {
        _logger.LogWarning("The observation handover buffer of session {SessionId} of workload instance {InstanceId} is full at " +
                           "{Bytes} bytes; it is released early and its owner reports an incomplete view", _sessionId, _instanceId,
            BufferedBytes);
        await _early.CancelAsync().ConfigureAwait(false);
        await ReportIncompleteAsync(CancellationToken.None).ConfigureAwait(false);
        await ReleaseAsync(flush: true).ConfigureAwait(false);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var complete = false;
        var outcome = ForcedOutcome;
        try
        {
            using var limit = new CancellationTokenSource(Remaining(), _time);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token, _early.Token);
            complete = await DrainAsync(bound.Token).ConfigureAwait(false);
            if (_early.IsCancellationRequested) outcome = BufferFullOutcome;
            else if (_openUnreachable) outcome = RedisErrorOutcome;
            else if (complete) outcome = CleanOutcome;
            complete &= outcome == CleanOutcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Record(ForcedOutcome);
            await ReleaseAsync(flush: false).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (!_early.IsCancellationRequested)
        {
            outcome = TimeoutOutcome;
            _logger.LogWarning("The observation handover of session {SessionId} of workload instance {InstanceId} did not finish " +
                               "within {Timeout}; its owner reports an incomplete view", _sessionId, _instanceId, _drainTimeout);
        }
        catch (OperationCanceledException)
        {
            outcome = BufferFullOutcome;
        }
        catch (Exception ex)
        {
            outcome = RedisErrorOutcome;
            _logger.LogWarning(ex, "The observation handover of session {SessionId} of workload instance {InstanceId} failed; its " +
                                   "owner reports an incomplete view", _sessionId, _instanceId);
        }

        Record(outcome);
        var holed = !complete || _checkpoints?.Marked == true;
        if (Volatile.Read(ref _disposed) == 0)
            _metrics.Incomplete(ObservationMetrics.OwnerSide, _instanceId, _sessionId, _instance.WorkloadId, holed);
        if (Volatile.Read(ref _disposed) != 0) _metrics.ForgetIncomplete(ObservationMetrics.OwnerSide, _instanceId, _sessionId);
        Volatile.Write(ref _ownerComplete, complete ? 1 : 0);
        if (!complete) await ReportIncompleteAsync(ct).ConfigureAwait(false);
        _checkpoints?.HandoverConcluded();
        Volatile.Write(ref _settled, complete || _checkpoints is not null ? 1 : 0);
        await ReleaseAsync(flush: true).ConfigureAwait(false);
        if (_checkpoints is not null) await _checkpoints.CheckpointNowAsync(ct).ConfigureAwait(false);
    }

    public Task<long> ReleaseAsync(bool flush)
    {
        lock (_lock)
        {
            if (_released) return _flushed.Task;
            _released = true;
        }

        _window.Dispose();
        _ = flush ? FlushAsync() : DropAsync();
        return _flushed.Task;
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        _metrics.ForgetIncomplete(ObservationMetrics.OwnerSide, _instanceId, _sessionId);
        _window.Dispose();
        _early.Dispose();
    }

    private void Record(string outcome) =>
        _metrics.Handover(_instance.WorkloadId, outcome, _time.GetElapsedTime(_registeredAt));

    private async Task<bool> DrainAsync(CancellationToken ct)
    {
        try
        {
            return await DrainCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _window.Dispose();
        }
    }

    private async Task<bool> DrainCoreAsync(CancellationToken ct)
    {
        await _localSessions.WhenOldLoopsExitedAsync(_instanceId, _sessionId, ct).ConfigureAwait(false);
        if (await AwaitOpenAsync(ct).ConfigureAwait(false) is not { } open) return false;
        if (await FindReaderAsync(ct).ConfigureAwait(false) is not { } reader)
        {
            _logger.LogWarning("This replica follows no observations of workload instance {InstanceId}, so the handover of session " +
                               "{SessionId} could not drain what preceded it", _instanceId, _sessionId);
            return false;
        }

        var drain = reader.BeginDrain(open.OpenId, _window);
        try
        {
            while (!drain.Completed.IsCompleted)
            {
                if (_open.Reopened.IsCompleted) return Reopened();
                await _readers.PollNowAsync(_instanceId, ct).ConfigureAwait(false);
                if (drain.Completed.IsCompleted) break;
                await NudgeAsync(drain.Completed, ct).ConfigureAwait(false);
            }

            await drain.Completed.WaitAsync(ct).ConfigureAwait(false);
            if (_open.Reopened.IsCompleted) return Reopened();
            if (!await _readers.PollNowAsync(_instanceId, ct).ConfigureAwait(false)) return Unpublished();
            var status = reader.Status;
            if (!Reached(reader, drain, open.OpenId)) return false;
            return open.PriorClosed && status.OpenGapReason is null && status.Complete;
        }
        finally
        {
            reader.EndDrain();
        }
    }

    private bool Reached(ObservationInstanceReader reader, ObservationDrain drain, StreamId openId)
    {
        if (drain.Outcome == ObservationDrainOutcome.Reached && reader.Position >= openId
            && ReferenceEquals(_readers.Find(_instanceId), reader))
            return true;
        _logger.LogWarning("The observation drain of session {SessionId} of workload instance {InstanceId} ended before it reached " +
                           "{OpenId}; its owner reports an incomplete view", _sessionId, _instanceId, openId);
        return false;
    }

    private bool Unpublished()
    {
        _logger.LogWarning("The observation reader of workload instance {InstanceId} could not publish after the drain of session " +
                           "{SessionId} ended; its owner reports an incomplete view", _instanceId, _sessionId);
        return false;
    }

    private bool Reopened()
    {
        _logger.LogWarning("Session {SessionId} of workload instance {InstanceId} opened its observation chain again while its " +
                           "handover was draining; its owner reports an incomplete view", _sessionId, _instanceId);
        return false;
    }

    private async Task<ObservationOpen?> AwaitOpenAsync(CancellationToken ct)
    {
        if (!_open.Opened.IsCompletedSuccessfully)
            await Task.WhenAny(_open.Opened, _open.Failed).WaitAsync(ct).ConfigureAwait(false);
        if (_open.Opened.IsCompletedSuccessfully && _open.Opened.Result is { } open) return open;
        if (_open.Failed.IsCompleted)
        {
            _openUnreachable = true;
            _logger.LogWarning("The observation chain of session {SessionId} of workload instance {InstanceId} could not be opened " +
                               "in Redis, so its handover releases instead of waiting", _sessionId, _instanceId);
        }
        else
            _logger.LogWarning("Session {SessionId} of workload instance {InstanceId} never opened an observation chain, so its " +
                               "handover has nothing to drain up to", _sessionId, _instanceId);
        return null;
    }

    private async Task<ObservationInstanceReader?> FindReaderAsync(CancellationToken ct)
    {
        if (_readers.Find(_instanceId) is { } known) return known;
        await _readers.RefreshNowAsync(ct).ConfigureAwait(false);
        return _readers.Find(_instanceId);
    }

    private async Task NudgeAsync(Task drained, CancellationToken ct)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var nudge = Task.Delay(PollNudge, _time, waiting.Token);
        await Task.WhenAny(drained, nudge).ConfigureAwait(false);
        await waiting.CancelAsync().ConfigureAwait(false);
    }

    private Task ReportIncompleteAsync(CancellationToken ct)
    {
        lock (_lock) return _reporting ??= ReportCoreAsync(ct);
    }

    private async Task ReportCoreAsync(CancellationToken ct)
    {
        await Task.Yield();
        var notified = await TellPluginAsync(ct).ConfigureAwait(false);
        if (!notified)
            _logger.LogWarning("The plugin owning workload instance {InstanceId} was not told that its new owner's view may be " +
                               "incomplete; nothing it publishes clears that for the rest of this session", _instanceId);
        _checkpoints?.MarkOwnerIncomplete(notified);
    }

    private async Task<bool> TellPluginAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            using var lease = await _gate.EnterAsync(_instanceId, _instance.WorkloadId, ct).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0) return false;
            var target = await _optIns.ResolveConsumerAsync(_instanceId, ct).ConfigureAwait(false);
            if (target is not { } live || live.Incarnation != _incarnation) return false;
            if (Volatile.Read(ref _disposed) != 0) return false;
            await live.Consumer.OnObservationGapAsync(new AdapterObservationGap(_instance, ObservationGapReason.OwnerIncomplete), ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Telling the plugin owning workload instance {InstanceId} that its new owner's view may be " +
                                   "incomplete failed", _instanceId);
            return false;
        }
    }

    private async Task FlushAsync()
    {
        await Task.Yield();
        try
        {
            while (Next() is { } buffered)
            {
                try
                {
                    await buffered.Dispatch().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "A frame the observation handover of workload instance {InstanceId} held back could not " +
                                           "be dispatched; the ones behind it still are", _instanceId);
                }
            }
        }
        finally
        {
            var dropped = Discard();
            if (dropped > 0) ReportHole(dropped);
            _flushed.TrySetResult(dropped);
        }
    }

    private async Task DropAsync()
    {
        await Task.Yield();
        var dropped = Discard();
        if (dropped > 0) ReportHole(dropped);
        _flushed.TrySetResult(dropped);
    }

    internal void ReportHole(long dropped)
    {
        _logger.LogWarning("Session {SessionId} of workload instance {InstanceId} acked frames from q {Q} that never reached " +
                           "the plugin; its owner reports an incomplete view", _sessionId, _instanceId, dropped);
        _checkpoints?.MarkOwnerIncomplete();
        _localSessions.ReportHole(_instanceId, _sessionId, dropped);
        _readers.Find(_instanceId)?.ReportOwnerHole();
    }

    private Buffered? Next()
    {
        lock (_lock)
        {
            if (!_buffer.TryDequeue(out var buffered)) return null;
            ReleaseLocked(buffered.Bytes);
            return buffered;
        }
    }

    private long Discard()
    {
        long lowest = 0;
        lock (_lock)
        {
            while (_buffer.TryDequeue(out var buffered))
            {
                ReleaseLocked(buffered.Bytes);
                if (buffered.Q > 0 && (lowest == 0 || buffered.Q < lowest)) lowest = buffered.Q;
            }
        }

        return lowest;
    }

    private long? TryReserveLocked(long cost)
    {
        if (cost > _capacityBytes - _bytes || !_budget.TryReserve(cost)) return null;
        _bytes += cost;
        return cost;
    }

    private void ReleaseLocked(long bytes)
    {
        _bytes -= bytes;
        _budget.Release(bytes);
    }

    private TimeSpan Remaining()
    {
        var left = _drainTimeout - _time.GetElapsedTime(_registeredAt);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private static long Cost(SessionEnvelope envelope) =>
        ObservationWriteQueue.DataCost(envelope.DataKind ?? string.Empty, envelope.MessageId,
            envelope.Payload is { } payload ? JsonMarshal.GetRawUtf8Value(payload).Length : 0);

    private readonly record struct Buffered(Func<Task> Dispatch, long Q, long Bytes);
}
