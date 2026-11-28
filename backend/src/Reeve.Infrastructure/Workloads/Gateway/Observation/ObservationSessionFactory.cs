using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed record ObservationReplicationServices(
    RedisObservationStore Store,
    ObservationShareProvider Shares,
    ObservationDispatchGate Gate,
    IObservationOptInResolver OptIns,
    IObservationReaders Readers,
    ObservationMetrics Metrics,
    IObservationAppendHints Hints);

internal sealed class ObservationSessionFactory : IObservationSessionFactory
{
    internal static readonly TimeSpan OptInTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan ReservationTimeout = TimeSpan.FromSeconds(2);

    private readonly IObservationReplicationMode _replicationMode;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly ObservationLocalSessions _localSessions;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ILogger _writerLogger;
    private readonly ILogger _checkpointLogger;
    private readonly ILogger _handoverLogger;
    private readonly Func<ObservationReplicationServices> _buildReplication;
    private readonly Lock _replicationLock = new();
    private ObservationReplicationServices? _replication;
    private readonly ObservationProcessBudget _budget;
    private readonly ObservationProcessBudget _handoverBudget;

    public ObservationSessionFactory(IObservationReplicationMode replicationMode, IOptions<WorkloadObservationReplicationOptions> options,
        ObservationLocalSessions localSessions, TimeProvider time, ILoggerFactory loggers,
        Func<ObservationReplicationServices> replication)
    {
        _replicationMode = replicationMode;
        _options = options.Value;
        _localSessions = localSessions;
        _time = time;
        _logger = loggers.CreateLogger<ObservationSessionFactory>();
        _writerLogger = loggers.CreateLogger<ObservationSessionWriter>();
        _checkpointLogger = loggers.CreateLogger<ObservationCheckpointer>();
        _handoverLogger = loggers.CreateLogger<ObservationHandover>();
        _buildReplication = replication;
        _budget = new ObservationProcessBudget(_options.WriterQueueProcessBytes);
        _handoverBudget = new ObservationProcessBudget(_options.HandoverBufferProcessBytes);
    }

    internal IObservationReplicationMode ReplicationMode => _replicationMode;

    public async Task<ObservationRegistration> ReserveAsync(Guid instanceId, Guid sessionId, long registeredAtTimestamp,
        CancellationToken ct)
    {
        var registration = new ObservationRegistration(instanceId, sessionId, registeredAtTimestamp, null);
        if (!_replicationMode.AnnouncesSessions) return registration;
        try
        {
            var generation = await Task.Run(() => Replication().Store.ReserveGenerationAsync(instanceId, sessionId, ct), ct)
                .WaitAsync(ReservationTimeout, _time, ct).ConfigureAwait(false);
            return registration with { Generation = generation };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reserving the observation generation of session {SessionId} of {InstanceId} failed or took " +
                                   "longer than {Timeout}; it is drawn at the first open", sessionId, instanceId, ReservationTimeout);
            return registration;
        }
    }

    public async Task<IObservationSession> CreateAsync(ObservationRegistration registration,
        Func<CancellationToken, Task<bool>> stillRegistered, Func<string, Task> closeConnection, CancellationToken ct)
    {
        if (!_replicationMode.AnnouncesSessions) return NoObservationSession.Instance;

        var replication = Replication();

        var instanceId = registration.InstanceId;
        var optIn = await ResolveOptInAsync(replication.OptIns, instanceId, ct).ConfigureAwait(false);
        var consumer = optIn.IsOff ? null : await ResolveConsumerAsync(replication, instanceId, ct).ConfigureAwait(false);
        var workloadId = consumer?.Instance.WorkloadId ?? string.Empty;
        if (consumer is null && !optIn.IsOff)
            workloadId = await ResolveWorkloadIdAsync(replication, instanceId, ct).ConfigureAwait(false);
        var queue = new ObservationWriteQueue(_options.WriterQueueBytes, _budget);
        var writer = new ObservationSessionWriter(instanceId, workloadId, registration.SessionId, optIn, replication.Store,
            replication.Shares, queue, _options, stillRegistered, closeConnection, _time, registration.RegisteredAtTimestamp,
            registration.Generation, replication.Hints, replication.Metrics, _writerLogger);
        var checkpointer = optIn.IsOff
            ? null
            : await BuildCheckpointerAsync(replication, registration, writer, ct).ConfigureAwait(false);
        var handover = consumer is { } target
            ? new ObservationHandover(registration.SessionId, target, replication.OptIns, checkpointer, replication.Gate,
                _localSessions, replication.Readers, writer.OpenSignal, registration.RegisteredAtTimestamp, _handoverBudget,
                _options, _time, replication.Metrics, _handoverLogger)
            : null;
        var local = optIn.IsOff ? NoObservationSession.NoLease : _localSessions.Enter(instanceId, registration.SessionId);
        var session = new ReplicatingObservationSession(instanceId, workloadId, optIn, writer,
            optIn.IsOff ? null : replication.Gate, local, checkpointer, handover,
            handover is not null ? handover.ReportHole : q => ReportHole(replication, registration, checkpointer, q));
        if (!optIn.IsOff)
            _localSessions.TrackOwner(instanceId, registration.SessionId, () => session.Report);
        return session;
    }

    private void ReportHole(ObservationReplicationServices replication, ObservationRegistration registration,
        ObservationCheckpointer? checkpointer, long q)
    {
        _logger.LogWarning("Session {SessionId} of workload instance {InstanceId} acked frames from q {Q} that never reached " +
                           "the plugin; its owner reports an incomplete view", registration.SessionId, registration.InstanceId, q);
        checkpointer?.MarkOwnerIncomplete();
        _localSessions.ReportHole(registration.InstanceId, registration.SessionId, q);
        replication.Readers.Find(registration.InstanceId)?.ReportOwnerHole();
    }

    private ObservationReplicationServices Replication()
    {
        lock (_replicationLock) return _replication ??= _buildReplication();
    }

    private async Task<ObservationCheckpointer?> BuildCheckpointerAsync(ObservationReplicationServices replication,
        ObservationRegistration registration, ObservationSessionWriter writer, CancellationToken ct)
    {
        using var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var target = await replication.OptIns.ResolveCheckpointsAsync(registration.InstanceId, resolving.Token).AsTask()
                .WaitAsync(OptInTimeout, _time, ct).ConfigureAwait(false);
            return target is not { } found
                ? null
                : new ObservationCheckpointer(found.Instance, registration.SessionId, found, replication.OptIns,
                    writer.CheckpointPosition, replication.Store, replication.Shares, replication.Gate, _options, _time,
                    replication.Metrics, _checkpointLogger);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Resolving the observation checkpoint source of workload {InstanceId} failed or took longer " +
                                   "than {Timeout}; the session publishes no checkpoints", registration.InstanceId, OptInTimeout);
            return null;
        }
        finally
        {
            await resolving.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task<ObservationConsumerTarget?> ResolveConsumerAsync(ObservationReplicationServices replication,
        Guid instanceId, CancellationToken ct)
    {
        using var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            return await replication.OptIns.ResolveConsumerAsync(instanceId, resolving.Token).AsTask()
                .WaitAsync(OptInTimeout, _time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Resolving the observation consumer of workload {InstanceId} failed or took longer than " +
                                   "{Timeout}; the session dispatches without a handover", instanceId, OptInTimeout);
            return null;
        }
        finally
        {
            await resolving.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task<string> ResolveWorkloadIdAsync(ObservationReplicationServices replication, Guid instanceId,
        CancellationToken ct)
    {
        using var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            return await replication.OptIns.ResolveWorkloadIdAsync(instanceId, resolving.Token).AsTask()
                .WaitAsync(OptInTimeout, _time, ct).ConfigureAwait(false) ?? string.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Resolving the workload id of {InstanceId} failed or took longer than {Timeout}; the session's " +
                                   "metrics carry none and are not recorded", instanceId, OptInTimeout);
            return string.Empty;
        }
        finally
        {
            await resolving.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task<ObservationOptIn> ResolveOptInAsync(IObservationOptInResolver resolver, Guid instanceId, CancellationToken ct)
    {
        using var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            return await resolver.ResolveAsync(instanceId, resolving.Token).AsTask().WaitAsync(OptInTimeout, _time, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Resolving the observation opt-ins of workload {InstanceId} failed or took longer than {Timeout}; " +
                                   "the session replicates nothing", instanceId, OptInTimeout);
            return ObservationOptIn.Off;
        }
        finally
        {
            await resolving.CancelAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class ReplicatingObservationSession(
    Guid instanceId,
    string workloadId,
    ObservationOptIn optIn,
    ObservationSessionWriter writer,
    ObservationDispatchGate? gate,
    IDisposable localSession,
    ObservationCheckpointer? checkpoints,
    ObservationHandover? handover,
    Action<long> reportHole) : IObservationSession
{
    private const int JsonNullLength = 4;

    internal bool OwnerComplete =>
        (handover is null || handover.Settled) && (checkpoints is null || !checkpoints.OwnerIncomplete);

    internal ObservationOwnerReport Report => new(instanceId, workloadId, OwnerComplete, writer.PausedFor);

    public long Assign(SessionEnvelope envelope, DateTimeOffset receivedAtUtc)
    {
        if (ObservationFrameClassifier.KindOf(envelope, optIn) is not { } kind) return 0;
        var receivedAtMs = receivedAtUtc.ToUnixTimeMilliseconds();
        if (envelope.Payload is not { } payload)
            return writer.Assign(kind, envelope.MessageId, receivedAtMs, JsonNullLength, 0, static _ => "null"u8.ToArray());
        return writer.Assign(kind, envelope.MessageId, receivedAtMs, JsonMarshal.GetRawUtf8Value(payload).Length, payload,
            static element => JsonMarshal.GetRawUtf8Value(element).ToArray());
    }

    public void Completed(long q)
    {
        if (q > 0) writer.Completed(q);
    }

    public void Abandoned(long q)
    {
        if (q <= 0) return;
        reportHole(q);
        writer.Dropped(q);
    }

    public ValueTask<IDisposable> EnterDispatchAsync(CancellationToken ct) =>
        gate is null ? new ValueTask<IDisposable>(NoObservationSession.NoLease)
            : gate.EnterAsync(instanceId, workloadId, ct);

    public ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch) =>
        handover is null ? new ValueTask<bool>(false) : handover.TryBufferAsync(envelope, q, dispatch);

    public (long Q, StreamId? ResumeId) CheckpointPosition() => writer.CheckpointPosition();

    public Task CheckpointNowAsync(CancellationToken ct) =>
        checkpoints is null ? Task.CompletedTask : checkpoints.CheckpointNowAsync(ct);

    public async Task RunAsync(CancellationToken ct)
    {
        if (checkpoints is null && handover is null)
        {
            await writer.RunAsync(ct).ConfigureAwait(false);
            return;
        }

        using var cadence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var publishing = checkpoints?.RunAsync(cadence.Token) ?? Task.CompletedTask;
        var handing = handover?.RunAsync(cadence.Token) ?? Task.CompletedTask;
        try
        {
            await writer.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await cadence.CancelAsync().ConfigureAwait(false);
            await handing.ConfigureAwait(false);
            await publishing.ConfigureAwait(false);
        }
    }

    private async Task DropBufferedAsync()
    {
        if (handover is null) return;
        var dropped = await handover.ReleaseAsync(flush: false).ConfigureAwait(false);
        if (dropped > 0) writer.Dropped(dropped);
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        try
        {
            await DropBufferedAsync().ConfigureAwait(false);
            await writer.CloseAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            localSession.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await DropBufferedAsync().ConfigureAwait(false);
            handover?.Dispose();
            checkpoints?.Dispose();
            await writer.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            localSession.Dispose();
        }
    }
}
