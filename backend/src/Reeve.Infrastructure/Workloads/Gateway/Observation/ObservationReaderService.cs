using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal readonly record struct ObservationReaderReport(Guid InstanceId, string WorkloadId, DateTimeOffset? IncompleteSince,
    bool Restorable);

internal readonly record struct ObservationRoundResult(bool Again, bool Delivered);

internal interface IObservationReaderHealth
{
    DateTimeOffset? LastSuccessfulRoundAt { get; }

    IReadOnlyList<ObservationReaderReport> Readers();
}

internal sealed partial class ObservationReaderService : BackgroundService, IObservationReaders, IObservationReaderViews,
    IObservationReaderHealth
{
    private static readonly IReadOnlyDictionary<Guid, ObservationRoundRead> EmptyReads =
        new Dictionary<Guid, ObservationRoundRead>();
    internal static readonly TimeSpan AliveExtendInterval = ObservationSweeper.AliveTtl / 4;

    private readonly IObservationReplicationMode _replicationMode;
    private readonly ObservationFollowSet _followSet;
    private readonly RedisObservationStore _store;
    private readonly ObservationShareProvider _shares;
    private readonly IClusterBus _bus;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger<ObservationReaderService> _logger;
    private readonly ObservationReaderSchedule _schedule;

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _polling = new(1, 1);
    private readonly Lock _roundLock = new();
    private TaskCompletionSource? _refreshRequest;
    private long _rounds;
    private long _failedRounds;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _lastSucceededAt;
    private long _refreshedAt;
    private bool _refreshed;
    private long? _aliveExtendedAt;
    private uint _rotation;

    internal ObservationReaderService(
        IObservationReplicationMode replicationMode,
        ObservationFollowSet followSet,
        RedisObservationStore store,
        ObservationShareProvider shares,
        IClusterBus bus,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time,
        ObservationMetrics metrics,
        ILogger<ObservationReaderService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _replicationMode = replicationMode;
        _followSet = followSet;
        _store = store;
        _shares = shares;
        _bus = bus;
        _options = options.Value;
        _time = time;
        _metrics = metrics;
        _logger = logger;
        _schedule = new ObservationReaderSchedule(_options.EffectiveReaderMode, _options.PollInterval, _options.IdlePollInterval,
            time);
        if (_options.ReaderMode is null)
            LogReaderModeResolved(_logger, _schedule.Mode);
    }

    internal IObservationReplicationMode ReplicationMode => _replicationMode;

    private bool Replicating => _replicationMode.Enabled;

    public ObservationInstanceReader? Find(Guid instanceId) => _followSet.Find(instanceId);

    ObservationReaderView? IObservationReaderViews.Find(Guid instanceId) =>
        Find(instanceId) is { } reader ? new ObservationReaderView(reader.Status, reader.CurrentSession, reader.LastQ, reader.Applied)
            : null;

    public async Task RefreshNowAsync(CancellationToken ct)
    {
        if (!Replicating) return;
        Task refreshed;
        lock (_roundLock) refreshed = (_refreshRequest ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        _schedule.RequestFull();
        Wake();
        await refreshed.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct)
    {
        if (!Replicating || _followSet.Find(instanceId) is null) return false;
        await _polling.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_followSet.Find(instanceId) is not { } reader) return false;
            var batch = await _store.ReadCursorsAsync([instanceId], ct).ConfigureAwait(false);
            var polledAt = _time.GetTimestamp();
            var cursor = batch.Cursors.GetValueOrDefault(instanceId);
            var count = ObservationBudget.ReplyCount(_options, cursor?.MaxEntryBytes ?? 0, 1);
            await reader.PollAsync(cursor, batch.RedisTime, polledAt, count, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Polling the observations of workload instance {InstanceId} on its own failed; the loop " +
                                   "carries on.", instanceId);
            return false;
        }
        finally
        {
            _polling.Release();
        }
    }

    internal long Rounds
    {
        get { lock (_roundLock) return _rounds; }
    }

    internal long FailedRounds
    {
        get { lock (_roundLock) return _failedRounds; }
    }

    public DateTimeOffset? LastSuccessfulRoundAt
    {
        get { lock (_roundLock) return _lastSucceededAt ?? _startedAt; }
    }

    public IReadOnlyList<ObservationReaderReport> Readers() =>
        [.. _followSet.Readers().Select(reader =>
            new ObservationReaderReport(reader.InstanceId, reader.WorkloadId, reader.Status.IncompleteSince,
                reader.Restorable))];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Replicating) return;

        lock (_roundLock) _startedAt = _time.GetUtcNow();
        LogReaderLoopStarted(_logger, _schedule.Mode, _options.PollInterval, _options.IdlePollInterval);
        using (_schedule.Subscribes
                   ? _bus.Subscribe<ObservationAppendedHint>(ClusterChannels.ObservationAppended, OnHintAsync, OnReconnectAsync)
                   : null)
        {
            await LoopAsync(stoppingToken).ConfigureAwait(false);
        }

        TaskCompletionSource? pending;
        lock (_roundLock) (pending, _refreshRequest) = (_refreshRequest, null);
        pending?.TrySetResult();
        await _followSet.DisposeAsync().ConfigureAwait(false);
    }

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        PublishMode();
        var wake = ObservationWake.Timer;
        while (!stoppingToken.IsCancellationRequested)
        {
            await KeepAliveIfDueAsync(stoppingToken).ConfigureAwait(false);
            var plan = _schedule.Next(wake);
            if (plan.Kind != ObservationRoundKind.None && !await RunRoundAsync(plan, stoppingToken).ConfigureAwait(false))
                break;
            wake = await WaitAsync(_schedule.Sleep(), stoppingToken).ConfigureAwait(false)
                ? ObservationWake.Signal
                : ObservationWake.Timer;
        }
    }

    private async Task<bool> RunRoundAsync(ObservationRoundPlan plan, CancellationToken stoppingToken)
    {
        var full = plan.Kind == ObservationRoundKind.Full;
        TaskCompletionSource? requested = null;
        if (full)
            lock (_roundLock) (requested, _refreshRequest) = (_refreshRequest, null);
        var succeeded = false;
        var result = default(ObservationRoundResult);
        Exception? failure = null;
        try
        {
            await _shares.GetShareAsync(stoppingToken).ConfigureAwait(false);
            if (requested is not null) await RefreshAsync(stoppingToken).ConfigureAwait(false);
            else await RefreshIfDueAsync(stoppingToken).ConfigureAwait(false);
            result = await PollAsync(full ? _followSet.Instances : [.. plan.Instances.Where(id => _followSet.Find(id) is not null)],
                stoppingToken).ConfigureAwait(false);
            succeeded = true;
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            failure = ex;
            return true;
        }
        finally
        {
            _schedule.Completed(plan.Kind, succeeded, result.Delivered, result.Again);
            if (failure is not null)
                _logger.LogWarning(failure, "An observation poll round failed; a full round follows in {Backoff}.",
                    _schedule.Backoff);
            _metrics.ReaderRound(full ? "full" : "dirty", plan.Cause);
            PublishMode();
            CompleteRound(succeeded);
            requested?.TrySetResult();
        }
    }

    internal async Task<bool> PollRoundAsync(CancellationToken ct) =>
        (await PollAsync(_followSet.Instances, ct).ConfigureAwait(false)).Again;

    private async Task<ObservationRoundResult> PollAsync(IReadOnlyList<Guid> instances, CancellationToken ct)
    {
        if (instances.Count == 0) return default;
        await _polling.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await PollInstancesAsync(instances, ct).ConfigureAwait(false);
        }
        catch when (!ct.IsCancellationRequested)
        {
            foreach (var instanceId in instances) _followSet.Find(instanceId)?.PollRoundFailed();
            throw;
        }
        finally
        {
            _polling.Release();
        }
    }

    private async Task<ObservationRoundResult> PollInstancesAsync(IReadOnlyList<Guid> instances, CancellationToken ct)
    {
        var batch = await _store.ReadCursorsAsync(instances, ct).ConfigureAwait(false);
        var polledAt = _time.GetTimestamp();
        var start = _rotation++;
        var serving = await PrepareServingAsync(instances, batch, polledAt, start, ct).ConfigureAwait(false);

        if (serving.Count == 0) return default;
        List<ObservationReadRequest>? reads = null;
        foreach (var item in serving)
            if (!item.Request.SkipRead) (reads ??= []).Add(item.Request);
        var read = reads is null
            ? EmptyReads
            : await _store.ReadEntriesAsync(reads, ct).ConfigureAwait(false);
        return await ApplyServingAsync(serving, read, ct).ConfigureAwait(false);
    }

    private async Task<List<(ObservationInstanceReader Reader, ObservationReadRequest Request)>> PrepareServingAsync(
        IReadOnlyList<Guid> instances, ObservationCursorBatch batch, long polledAt, uint start, CancellationToken ct)
    {
        long projected = 0;
        var serving = new List<(ObservationInstanceReader Reader, ObservationReadRequest Request)>(instances.Count);
        for (var i = 0; i < instances.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var instanceId = instances[(int)((start + (uint)i) % (uint)instances.Count)];
            if (_followSet.Find(instanceId) is not { } reader) continue;

            var cursor = batch.Cursors.GetValueOrDefault(instanceId);
            var maxEntry = cursor?.MaxEntryBytes ?? 0;
            var count = ObservationBudget.ReplyCount(_options, maxEntry, instances.Count);
            var cost = count * ObservationBudget.EntryCost(maxEntry);
            if (serving.Count > 0 && projected + cost > _options.ReaderMaxReplyBytes) continue;
            projected += cost;

            try
            {
                serving.Add((reader, await reader.PrepareAsync(cursor, batch.RedisTime, polledAt, count, ct).ConfigureAwait(false)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Preparing the observation read of workload instance {InstanceId} failed; the loop " +
                                       "carries on with the rest.", instanceId);
            }
        }

        return serving;
    }

    private async Task<ObservationRoundResult> ApplyServingAsync(
        List<(ObservationInstanceReader Reader, ObservationReadRequest Request)> serving,
        IReadOnlyDictionary<Guid, ObservationRoundRead> read,
        CancellationToken ct)
    {
        var again = false;
        var delivered = false;
        foreach (var (reader, request) in serving)
        {
            ct.ThrowIfCancellationRequested();
            var result = request.SkipRead
                ? new ObservationRoundRead([], null)
                : read.GetValueOrDefault(request.InstanceId);
            if (result.Failure is { } failure)
            {
                reader.PollRoundFailed();
                _logger.LogWarning(failure, "Reading the observations of workload instance {InstanceId} failed; the loop " +
                                            "carries on with the rest.", request.InstanceId);
                continue;
            }

            try
            {
                var entries = result.Entries ?? [];
                again |= await reader.ApplyReadAsync(entries, request.Count, ct).ConfigureAwait(false);
                delivered |= entries.Count > 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Applying the observations of workload instance {InstanceId} failed; the loop " +
                                       "carries on with the rest.", request.InstanceId);
            }
        }

        return new ObservationRoundResult(again, delivered);
    }

    internal async Task KeepAliveIfDueAsync(CancellationToken ct)
    {
        if (_aliveExtendedAt is { } at && _time.GetElapsedTime(at) < AliveExtendInterval) return;
        try
        {
            await _store.ExtendAliveAsync(ObservationSweeper.AliveTtl, ct).ConfigureAwait(false);
            _aliveExtendedAt = _time.GetTimestamp();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Extending the observation liveness key failed; the next round tries again.");
        }
    }

    internal async Task RefreshIfDueAsync(CancellationToken ct)
    {
        var due = !_refreshed
                  || _time.GetElapsedTime(_refreshedAt).TotalSeconds >= _options.InstanceCountCacheSeconds;
        if (due) await RefreshAsync(ct).ConfigureAwait(false);
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await _followSet.RefreshAsync(ct).ConfigureAwait(false);
        _refreshed = true;
        _refreshedAt = _time.GetTimestamp();
    }

    public override void Dispose()
    {
        _wake.Dispose();
        _polling.Dispose();
        base.Dispose();
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CompleteRound(bool succeeded)
    {
        lock (_roundLock)
        {
            _rounds++;
            if (succeeded) _lastSucceededAt = _time.GetUtcNow();
            else _failedRounds++;
        }
    }

    private async Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            return await _wake.WaitAsync(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private Task OnHintAsync(ObservationAppendedHint hint, CancellationToken ct)
    {
        if (_followSet.Find(hint.InstanceId) is not null && _schedule.Hint(hint.InstanceId)) Wake();
        return Task.CompletedTask;
    }

    private Task OnReconnectAsync(CancellationToken ct)
    {
        _schedule.RequestFull();
        Wake();
        return Task.CompletedTask;
    }

    private void PublishMode() =>
        _metrics.ReaderMode(_schedule.Mode.ToString().ToLowerInvariant(),
            _schedule.Mode != ObservationReaderMode.Adaptive ? "steady" : _schedule.Busy ? "busy" : "idle");

    [LoggerMessage(Level = LogLevel.Information, Message = "Observation reader mode resolved to {ReaderMode} from the configured poll intervals")]
    private static partial void LogReaderModeResolved(ILogger logger, ObservationReaderMode readerMode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Observation reader loop started (mode {Mode}, interval {Interval}, idle interval {Idle}).")]
    private static partial void LogReaderLoopStarted(ILogger logger, ObservationReaderMode mode, TimeSpan interval, TimeSpan idle);
}
