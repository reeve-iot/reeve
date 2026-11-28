using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public sealed class RedisObservationStore : IObservationViewStore
{
    public const int MaxAttempts = ObservationTransactions.MaxAttempts;

    private readonly ObservationTransactions _transactions;
    private readonly ObservationSessionChain _chain;
    private readonly ObservationWrites _writes;
    private readonly ObservationCheckpoints _checkpoints;
    private readonly ObservationTrimmer _trimmer;
    private readonly ObservationInstances _instances;
    private readonly ObservationReads _reads;
    private readonly ObservationSweepStore _sweep;

    internal RedisObservationStore(ObservationRedisConnection connection, ObservationMetrics metrics,
        ILogger<RedisObservationStore> logger)
    {
        _transactions = new ObservationTransactions(connection, metrics);
        _reads = new ObservationReads(_transactions, logger);
        _trimmer = new ObservationTrimmer(_transactions, logger);
        _chain = new ObservationSessionChain(_transactions, logger);
        _writes = new ObservationWrites(_transactions, _trimmer, logger);
        _checkpoints = new ObservationCheckpoints(_transactions, _trimmer, logger);
        _instances = new ObservationInstances(_transactions);
        _sweep = new ObservationSweepStore(connection, _transactions);
    }

    internal RedisObservationStore(IConnectionMultiplexer multiplexer, ObservationMetrics metrics,
        ILogger<RedisObservationStore> logger)
        : this(new ObservationRedisConnection(multiplexer), metrics, logger)
    {
    }

    internal long Conflicts => _transactions.Conflicts;

    public Task<ObservationOpenResult> OpenAsync(Guid instanceId, Guid sessionId, long? generation, string opt, bool force,
        CancellationToken ct = default, string? nonce = null) =>
        _chain.OpenAsync(instanceId, sessionId, generation, opt, force, nonce, ct);

    public Task<long> ReserveGenerationAsync(Guid instanceId, Guid sessionId, CancellationToken ct = default) =>
        _chain.ReserveGenerationAsync(instanceId, sessionId, ct);

    public Task<bool> WithdrawPendingAsync(Guid instanceId, Guid sessionId, CancellationToken ct = default) =>
        _chain.WithdrawPendingAsync(instanceId, sessionId, ct);

    public Task<ObservationAppendResult> AppendAsync(Guid instanceId, Guid sessionId, IReadOnlyList<ObservationEntry> entries,
        long assignedQ, long shareBytes, string nonce, CancellationToken ct = default) =>
        _writes.AppendAsync(instanceId, sessionId, entries, assignedQ, shareBytes, nonce, ct);

    public Task<ObservationHeartbeatResult> HeartbeatAsync(Guid instanceId, Guid sessionId, long assignedQ, string? paused,
        long shareBytes, string nonce, bool trim = true, CancellationToken ct = default) =>
        _writes.HeartbeatAsync(instanceId, sessionId, assignedQ, paused, shareBytes, trim, nonce, ct);

    public Task<ObservationWriteStatus> RearmAsync(Guid instanceId, Guid sessionId, string current, string next,
        CancellationToken ct = default) =>
        _chain.RearmAsync(instanceId, sessionId, current, next, ct);

    internal Task<ObservationSnapshot> ReadSnapshotAsync(Guid instanceId, CancellationToken ct = default) =>
        _transactions.ReadAsync(instanceId, ct);

    internal Task<ObservationAppendResult> AppendOnceAsync(ObservationSnapshot snap, Guid instanceId, Guid sessionId,
        IReadOnlyList<ObservationEntry> entries, long assignedQ, string nonce, CancellationToken ct = default) =>
        _writes.AppendOnceAsync(snap, instanceId, sessionId, entries, assignedQ, nonce, ct);

    internal Task<ObservationHeartbeatResult> HeartbeatOnceAsync(ObservationSnapshot snap, Guid instanceId, Guid sessionId,
        long assignedQ, string? paused, string nonce, CancellationToken ct = default) =>
        _writes.HeartbeatOnceAsync(snap, instanceId, sessionId, assignedQ, paused, nonce, null, ct);

    internal Task<(bool Committed, ObservationOpenResult Result)> OpenOnceAsync(ObservationSnapshot snap, Guid instanceId,
        Guid sessionId, long? generation, string opt, bool force, string nonce, CancellationToken ct = default) =>
        _chain.OpenOnceAsync(snap, instanceId, ObservationValues.Session(sessionId), generation, opt, force, nonce, ct);

    internal Task<(bool Committed, ObservationWriteStatus Status)> RearmOnceAsync(ObservationSnapshot snap, Guid instanceId,
        Guid sessionId, string current, string next, CancellationToken ct = default) =>
        _chain.RearmOnceAsync(snap, instanceId, sessionId, current, next, ct);

    public Task<ObservationWriteStatus> CloseAsync(Guid instanceId, Guid sessionId, long lastAssignedQ,
        CancellationToken ct = default) =>
        _chain.CloseAsync(instanceId, sessionId, lastAssignedQ, ct);

    public Task<bool> TaintAsync(Guid instanceId, Guid? sessionId, CancellationToken ct = default) =>
        _chain.TaintAsync(instanceId, sessionId, ct);

    public Task<bool> RepairAsync(Guid instanceId, CancellationToken ct = default) =>
        _instances.RepairAsync(instanceId, ct);

    internal Task ProbeWriteAsync(Guid instanceId, CancellationToken ct = default) =>
        _instances.ProbeWriteAsync(instanceId, ct);

    public Task RegisterInstanceAsync(Guid instanceId, CancellationToken ct = default) =>
        _instances.RegisterAsync(instanceId, ct);

    public Task<long> CountInstancesAsync(CancellationToken ct = default) =>
        _instances.CountAsync(ct);

    public Task<ObservationCursorScan> ScanCursorsAsync(CancellationToken ct = default) =>
        _sweep.ScanCursorsAsync(ct);

    public Task<IReadOnlySet<Guid>> WithoutCursorAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct = default) =>
        _sweep.WithoutCursorAsync(instanceIds, ct);

    public Task<bool> ExtendAliveAsync(TimeSpan ttl, CancellationToken ct = default) =>
        _sweep.ExtendAliveAsync(ttl, ct);

    public Task<bool> CreateAliveAsync(TimeSpan ttl, CancellationToken ct = default) =>
        _sweep.CreateAliveAsync(ttl, ct);

    public Task<IReadOnlyList<Guid>> ReadInstanceSetAsync(CancellationToken ct = default) =>
        _sweep.ReadInstanceSetAsync(ct);

    public Task RemoveInstanceAsync(Guid instanceId, CancellationToken ct = default) =>
        _sweep.RemoveInstanceAsync(instanceId, ct);

    public Task<ObservationCheckpointStatus> CheckpointAsync(Guid instanceId, Guid sessionId, long q, StreamId resumeId,
        bool complete, string json, long shareBytes, CancellationToken ct = default) =>
        _checkpoints.CheckpointAsync(instanceId, sessionId, q, resumeId, complete, json, shareBytes, ct);

    public Task<bool> RequestCheckpointAsync(Guid instanceId, TimeSpan minInterval, CancellationToken ct = default) =>
        _checkpoints.RequestCheckpointAsync(instanceId, minInterval, ct);

    public Task<IReadOnlyDictionary<Guid, long?>> ReadMeasuredAsync(IReadOnlyList<Guid> instanceIds,
        CancellationToken ct = default) =>
        _sweep.ReadMeasuredAsync(instanceIds, ct);

    public Task<long> TrimAsync(Guid instanceId, long shareBytes, CancellationToken ct = default) =>
        _trimmer.TrimAsync(instanceId, shareBytes, ct);

    public Task<bool> ForgetAsync(Guid instanceId, TimeSpan dormantAfter, CancellationToken ct = default) =>
        _checkpoints.ForgetAsync(instanceId, dormantAfter, ct);

    public Task<IReadOnlyList<ObservationStreamEntry>> ReadEntriesAsync(Guid instanceId, StreamId after, int count,
        CancellationToken ct = default) =>
        _reads.ReadEntriesAsync(instanceId, after, count, ct);

    internal Task<IReadOnlyDictionary<Guid, ObservationRoundRead>> ReadEntriesAsync(
        IReadOnlyList<ObservationReadRequest> reads, CancellationToken ct = default) =>
        _reads.ReadEntriesAsync(reads, ct);

    public Task<ObservationCursorBatch> ReadCursorsAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct = default) =>
        _reads.ReadCursorsAsync(instanceIds, ct);

    public Task<(StreamId LastId, long Length)> ReadStreamEndAsync(Guid instanceId, CancellationToken ct = default) =>
        _reads.ReadStreamEndAsync(instanceId, ct);

    public Task<ObservationCursor?> ReadCursorAsync(Guid instanceId, CancellationToken ct = default) =>
        _checkpoints.ReadCursorAsync(instanceId, ct);

    public Task<ObservationCheckpointRecord?> ReadCheckpointAsync(Guid instanceId, CancellationToken ct = default) =>
        _checkpoints.ReadCheckpointAsync(instanceId, ct);
}
