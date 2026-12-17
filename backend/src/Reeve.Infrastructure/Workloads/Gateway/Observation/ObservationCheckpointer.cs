using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed partial class ObservationCheckpointer : IDisposable
{
    public static readonly TimeSpan HintInterval = TimeSpan.FromSeconds(10);

    private const long Untold = 1;
    private const long Told = 2;

    private readonly WorkloadInstanceRef _instance;
    private readonly Guid _sessionId;
    private long _incarnation;
    private readonly IObservationOptInResolver _optIns;
    private readonly Func<(long Q, StreamId? ResumeId)> _position;
    private readonly RedisObservationStore _store;
    private readonly ObservationShareProvider _shares;
    private readonly ObservationDispatchGate _gate;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger _logger;

    private readonly SemaphoreSlim _creating = new(1, 1);
    private long _writtenQ;
    private long _ownerIncomplete;
    private int _unproven;
    private long _marks;
    private DateTimeOffset _attemptedAt;
    private long _honouredHint;
    private DateTimeOffset _honouredHintAt = DateTimeOffset.MinValue;
    private bool _tooLargeLogged;
    private bool _pluginFaulted;
    private int _disposed;

    public ObservationCheckpointer(
        WorkloadInstanceRef instance,
        Guid sessionId,
        ObservationCheckpointTarget target,
        IObservationOptInResolver optIns,
        Func<(long Q, StreamId? ResumeId)> position,
        RedisObservationStore store,
        ObservationShareProvider shares,
        ObservationDispatchGate gate,
        WorkloadObservationReplicationOptions options,
        TimeProvider time,
        ObservationMetrics metrics,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _instance = instance;
        _sessionId = sessionId;
        _incarnation = target.Incarnation;
        _optIns = optIns;
        _position = position;
        _store = store;
        _shares = shares;
        _gate = gate;
        _options = options;
        _time = time;
        _metrics = metrics;
        _logger = logger;
        _attemptedAt = time.GetUtcNow();
    }

    public bool OwnerIncomplete => Volatile.Read(ref _unproven) != 0 || Interlocked.Read(ref _ownerIncomplete) != 0;

    public bool Marked => Interlocked.Read(ref _ownerIncomplete) != 0;

    public void AwaitingHandover() => Volatile.Write(ref _unproven, 1);

    public void HandoverConcluded() => Volatile.Write(ref _unproven, 0);

    internal long Accepted { get; private set; }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        _metrics.ForgetIncomplete(ObservationMetrics.OwnerSide, _instance.InstanceId, _sessionId);
        _creating.Dispose();
    }

    public void MarkOwnerIncomplete() => MarkOwnerIncomplete(pluginNotified: false);

    public void MarkOwnerIncomplete(bool pluginNotified)
    {
        Interlocked.Increment(ref _marks);
        if (pluginNotified) Interlocked.CompareExchange(ref _ownerIncomplete, Told, 0);
        else Interlocked.Exchange(ref _ownerIncomplete, Untold);
        ReportIncomplete(true);
    }

    public Task CheckpointNowAsync(CancellationToken ct) => CreateAsync(null, ct);

    public async Task RunAsync(CancellationToken ct)
    {
        var interval = _options.CheckpointInterval < HintInterval ? _options.CheckpointInterval : HintInterval;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, _time, ct).ConfigureAwait(false);
                await TickAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The observation checkpoint loop of workload instance {InstanceId} stopped",
                _instance.InstanceId);
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        ObservationCursor? cursor;
        try
        {
            cursor = await _store.ReadCursorAsync(_instance.InstanceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCursorReadFailed(_logger, ex, _instance.InstanceId);
            return;
        }

        if (cursor is null || cursor.SessionId != _sessionId) return;
        var now = _time.GetUtcNow();
        var hinted = HintDue(cursor, now);
        if (!hinted && !IntervalDue(now)) return;
        if (hinted)
        {
            _honouredHint = cursor.CheckpointRequestedAtMs;
            _honouredHintAt = now;
        }

        await CreateAsync(cursor, ct).ConfigureAwait(false);
    }

    private bool HintDue(ObservationCursor cursor, DateTimeOffset now) =>
        cursor.CheckpointRequestedAtMs > 0 && cursor.CheckpointRequestedAtMs != _honouredHint
        && now - _honouredHintAt >= HintInterval;

    private bool IntervalDue(DateTimeOffset now) =>
        now - _attemptedAt >= _options.CheckpointInterval && _position().Q > _writtenQ;

    private async Task CreateAsync(ObservationCursor? cursor, CancellationToken ct)
    {
        try
        {
            await _creating.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        try
        {
            cursor ??= await _store.ReadCursorAsync(_instance.InstanceId, ct).ConfigureAwait(false);
            if (cursor is null || cursor.SessionId != _sessionId)
            {
                LogCheckpointNotOwner(_logger, _instance.InstanceId, _sessionId);
                return;
            }

            var (q, resumeId) = _position();
            var mark = Interlocked.Read(ref _marks);
            var before = Interlocked.Read(ref _ownerIncomplete);
            var unproven = Volatile.Read(ref _unproven) != 0;
            if (await AskPluginAsync(ct).ConfigureAwait(false) is not { } checkpoint) return;
            var incomplete = unproven || before != 0 || Interlocked.Read(ref _ownerIncomplete) != 0;
            var (sinceQ, sinceResume) = _position();
            if (sinceQ < q) (q, resumeId) = (sinceQ, sinceResume);
            var share = await _shares.GetShareAsync(ct).ConfigureAwait(false);
            var status = await _store.CheckpointAsync(_instance.InstanceId, _sessionId, q, resumeId ?? cursor.OpenId,
                checkpoint.Complete && !incomplete, checkpoint.Json, share, ct).ConfigureAwait(false);
            Record(status, q);
            if (status == ObservationCheckpointStatus.Accepted)
                _metrics.CheckpointWritten(_instance.WorkloadId, Encoding.UTF8.GetByteCount(checkpoint.Json ?? string.Empty));
            if (before == Told && checkpoint.Complete && status == ObservationCheckpointStatus.Accepted) Clear(mark);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Publishing an observation checkpoint of workload instance {InstanceId} failed",
                _instance.InstanceId);
        }
        finally
        {
            _creating.Release();
        }
    }

    private async Task<AdapterObservationCheckpoint?> AskPluginAsync(CancellationToken ct)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || await CurrentPluginAsync(ct).ConfigureAwait(false) is not { } target) return null;
            using var lease = await _gate.EnterAsync(_instance.InstanceId, _instance.WorkloadId, ct).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0) return null;
            var current = await _optIns.ResolveCheckpointsAsync(_instance.InstanceId, ct).ConfigureAwait(false);
            if (current is not { } live || live.Incarnation != target.Incarnation) return null;
            var checkpoint = await live.Source.CreateCheckpointAsync(_instance, ct).ConfigureAwait(false);
            _pluginFaulted = false;
            return checkpoint;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_pluginFaulted)
            {
                _pluginFaulted = true;
                LogCheckpointCreationFailed(_logger, PooledCallFailures.MetPoolAbsence(ex) ? LogLevel.Warning : LogLevel.Error, ex, _instance.InstanceId);
            }

            return null;
        }
        finally
        {
            _attemptedAt = _time.GetUtcNow();
        }
    }

    private async Task<ObservationCheckpointTarget?> CurrentPluginAsync(CancellationToken ct)
    {
        var target = await _optIns.ResolveCheckpointsAsync(_instance.InstanceId, ct).ConfigureAwait(false);
        if (target is not { } live) return null;
        if (live.Incarnation != Volatile.Read(ref _incarnation))
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            Volatile.Write(ref _incarnation, live.Incarnation);
            MarkOwnerIncomplete();
            _logger.LogWarning("The plugin owning workload instance {InstanceId} was loaded again under the same id; this " +
                               "session publishes from the new one, and claims completeness for nothing it publishes",
                _instance.InstanceId);
        }
        return live;
    }

    private void Clear(long mark)
    {
        if (Interlocked.Read(ref _marks) != mark) return;
        Interlocked.Exchange(ref _ownerIncomplete, 0);
        ReportIncomplete(false);
        LogOwnerCheckpointCompleteAgain(_logger, _instance.InstanceId);
    }

    private void ReportIncomplete(bool holedNow)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _metrics.Incomplete(ObservationMetrics.OwnerSide, _instance.InstanceId, _sessionId, _instance.WorkloadId, holedNow);
        if (Volatile.Read(ref _disposed) != 0)
            _metrics.ForgetIncomplete(ObservationMetrics.OwnerSide, _instance.InstanceId, _sessionId);
    }

    private void Record(ObservationCheckpointStatus status, long q)
    {
        switch (status)
        {
            case ObservationCheckpointStatus.Accepted:
                _writtenQ = q;
                Accepted++;
                LogCheckpointPublished(_logger, _instance.InstanceId, q);
                break;
            case ObservationCheckpointStatus.TooLarge:
                if (_tooLargeLogged) break;
                _tooLargeLogged = true;
                _logger.LogWarning("The checkpoint the plugin owning workload instance {InstanceId} published does not fit " +
                                   "the instance's share of Redis; nothing was stored", _instance.InstanceId);
                break;
            default:
                LogCheckpointNotStored(_logger, _instance.InstanceId, q, status);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reading the cursor of workload instance {InstanceId} for its checkpoint cadence failed")]
    private static partial void LogCursorReadFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload instance {InstanceId} no longer has session {SessionId} as its observation owner; no checkpoint was published")]
    private static partial void LogCheckpointNotOwner(ILogger logger, Guid instanceId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The plugin owning workload instance {InstanceId} published a complete checkpoint after its handover was reported incomplete; its owner vouches for itself again")]
    private static partial void LogOwnerCheckpointCompleteAgain(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Published an observation checkpoint of workload instance {InstanceId} at q {Q}")]
    private static partial void LogCheckpointPublished(ILogger logger, Guid instanceId, long q);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The observation checkpoint of workload instance {InstanceId} at q {Q} was not stored: {Status}")]
    private static partial void LogCheckpointNotStored(ILogger logger, Guid instanceId, long q, ObservationCheckpointStatus status);

    [LoggerMessage(Message = "The plugin owning workload instance {InstanceId} threw while creating an observation checkpoint; the next interval asks again")]
    private static partial void LogCheckpointCreationFailed(ILogger logger, LogLevel level, Exception exception, Guid instanceId);
}
