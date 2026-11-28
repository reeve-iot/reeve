using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using GatewayAwaitOutcome = Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandAwaitOutcome;
using GatewayDispatch = Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandDispatch;

namespace Reeve.PluginDev.Observe;

internal sealed record ObserveReplayOptions(
    TimeSpan Timeout,
    int BatchIntervalMs,
    int PollMs,
    bool AllowSharedRedis)
{
    public const int DefaultTimeoutSeconds = 30;
    public const int DefaultBatchIntervalMs = 5;
    public const int DefaultPollMs = 20;

    public static ObserveReplayOptions Default { get; } = new(TimeSpan.FromSeconds(DefaultTimeoutSeconds),
        DefaultBatchIntervalMs, DefaultPollMs, AllowSharedRedis: false);
}

internal sealed record ObserveReplayReport(
    int FramesReplayed,
    int FramesReplicated,
    int ObservationsDelivered,
    int ObservationsFailed,
    IReadOnlyList<(ObservationGapReason Reason, int Count)> Gaps,
    string? FollowerEffect,
    JsonDifference? Difference,
    string? CheckpointProblem)
{
    public bool Replicated => FramesReplicated > 0 && ObservationsDelivered >= FramesReplicated;

    public bool Passed => FollowerEffect is null && Difference is null && CheckpointProblem is null && Replicated;
}

internal sealed class ObserveReplayRunner(ObservePluginCopy owner, ObservePluginCopy follower, ILogger logger)
{
    private const int ReadBatch = 100;

    public async Task<ObserveReplayReport> RunAsync(string redisEndpoint, Guid instanceId, string workloadId,
        IReadOnlyList<ObserveFrame> frames, ObserveReplayOptions options, CancellationToken ct)
    {
        var instance = new WorkloadInstanceRef(instanceId, workloadId);
        var optIn = OptIn(owner);
        var followerOptIn = OptIn(follower);
        if (!string.Equals(optIn.Opt, followerOptIn.Opt, StringComparison.Ordinal))
            throw ObserveReplayException.Usage(
                "The two copies of the plugin opt into different frames, so no replica would ever be replicated to.");

        var replicable = frames.Count(frame => Replicated(frame, optIn) is not null);
        if (replicable == 0) throw ObserveReplayException.Usage(NothingToReplicate(frames, optIn));

        var replication = Tuned(options);
        using var meters = new ObserveMeterFactory();
        var metrics = new ObservationMetrics(meters);
        using var ownerConnection = await ReeveRedisConfiguration.ConnectAsync(redisEndpoint,
            configuration => configuration.AbortOnConnectFail = false);
        await GuardAsync(ownerConnection, redisEndpoint, options);
        using var followerConnection = await ReeveRedisConfiguration.ConnectAsync(redisEndpoint,
            configuration => configuration.AbortOnConnectFail = false);
        var ownerStore = new RedisObservationStore(ownerConnection, metrics, NullLogger<RedisObservationStore>.Instance);
        var followerStore = new RedisObservationStore(followerConnection, metrics, NullLogger<RedisObservationStore>.Instance);

        var recorder = new ObserveRecordingConsumer(follower.Consumer);
        var shares = new ObservationShareProvider(ct => ownerStore.CountInstancesAsync(ct), Options.Create(replication),
            TimeProvider.System, metrics,
            NullLogger<ObservationShareProvider>.Instance);
        var gate = new ObservationDispatchGate(Options.Create(replication), TimeProvider.System, metrics,
            NullLogger<ObservationDispatchGate>.Instance);

        var baseline = (await owner.Checkpoints!.CreateCheckpointAsync(instance, ct))?.Json;

        var reader = new ObservationInstanceReader(instance, optIn.Opt, instanceId, 1, follower.Checkpoints is not null,
            new ReplayRouter(new ReplayPlugin(follower.Plugin, recorder, follower.Checkpoints)), followerStore, new ObservationLocalSessions(TimeProvider.System), gate,
            new ObservationPresence(new NoSessions(), TimeProvider.System),
            new ObservationProcessBudget(replication.ReaderQueueProcessBytes), replication, TimeProvider.System, metrics,
            NullLogger.Instance);

        var sessionId = Guid.NewGuid();
        var writer = new ObservationSessionWriter(instanceId, workloadId, sessionId, optIn, ownerStore, shares,
            new ObservationWriteQueue(replication.WriterQueueBytes, new ObservationProcessBudget(replication.WriterQueueProcessBytes)),
            replication, _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System,
            TimeProvider.System.GetTimestamp(), null, NoObservationAppendHints.Instance, metrics, NullLogger.Instance);

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var replicated = 0;
        try
        {
            _ = writer.RunAsync(stopping.Token);
            try
            {
                await writer.WaitForStateAsync(ObservationWriterState.Open, ct).WaitAsync(options.Timeout, ct);
            }
            catch (TimeoutException)
            {
                throw ObserveReplayException.Usage(
                    $"The owner's writer never opened its stream on {redisEndpoint} within {options.Timeout.TotalSeconds:0} seconds.");
            }

            foreach (var frame in frames)
            {
                var q = Replicated(frame, optIn) is { } kind
                    ? writer.Assign(kind, frame.MessageId, frame.ReceivedAtMs, Encoding.UTF8.GetBytes(frame.PayloadJson))
                    : 0;
                if (q > 0) replicated++;
                await IngestAsync(writer, frame, q, ct);
            }

            await PumpAsync(followerStore, reader, instanceId, () => recorder.Delivered >= replicated, options, ct);
            await writer.CloseAsync(ct);
            await PumpAsync(followerStore, reader, instanceId, () => recorder.Delivered >= replicated, options, ct);
        }
        finally
        {
            await stopping.CancelAsync();
            await BestEffortAsync(async () => await writer.DisposeAsync(), options.Timeout, "the writer");
            await BestEffortAsync(async () => await reader.DisposeAsync(), options.Timeout, "the reader");
            await BestEffortAsync(() => ClearAsync(ownerConnection, instanceId), options.Timeout, "the replay's Redis keys");
        }

        var ownerState = (await owner.Checkpoints!.CreateCheckpointAsync(instance, ct))?.Json;
        var followerState = (await follower.Checkpoints!.CreateCheckpointAsync(instance, ct))?.Json;
        if (ownerState is null && followerState is null)
            throw ObserveReplayException.Usage("Neither copy published a checkpoint, so there is no state to compare.");
        logger.LogDebug("Owner checkpoint {Owner}; follower checkpoint {Follower}.", ownerState, followerState);

        var problem = ObserveCheckpoints.Problem(baseline, ownerState, followerState);
        var difference = problem is null
            ? JsonStructuralDiff.FirstDifference(ObserveCheckpoints.Parse(ownerState), ObserveCheckpoints.Parse(followerState))
            : null;
        return new ObserveReplayReport(frames.Count, replicated, recorder.Observations, recorder.Failed, recorder.Gaps,
            follower.Host.Effects.First, difference, problem);
    }

    private async Task IngestAsync(ObservationSessionWriter writer, ObserveFrame frame, long q, CancellationToken ct)
    {
        var dispatched = true;
        try
        {
            await owner.Ingestor.IngestAdapterDataFrameAsync(frame.Kind, frame.PayloadJson, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            dispatched = false;
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The owner's ingestor threw handling frame {MessageId} of kind {Kind}; keeping the run.",
                frame.MessageId, frame.Kind);
        }
        finally
        {
            if (q > 0)
            {
                if (dispatched) writer.Completed(q);
                else writer.Dropped(q);
            }
        }
    }

    private static ObservationOptIn OptIn(ObservePluginCopy copy) =>
        ObservationOptIn.From(copy.Consumer.ObservedDataKinds, copy.Consumer.ObservedTelemetry, copy.PluginTypeId,
            copy.PluginVersion);

    private static string? Replicated(ObserveFrame frame, ObservationOptIn optIn)
    {
        var snapshot = string.Equals(frame.Kind, ObservationOptIn.SnapshotKind, StringComparison.Ordinal);
        var envelope = new SessionEnvelope(frame.MessageId,
            snapshot ? SessionFrameType.Snapshot : SessionFrameType.Data, null, snapshot ? null : frame.Kind);
        return ObservationFrameClassifier.KindOf(envelope, optIn);
    }

    private static string NothingToReplicate(IReadOnlyList<ObserveFrame> frames, ObservationOptIn optIn)
    {
        var opted = optIn.DataKinds.Order(StringComparer.Ordinal).Concat(Telemetry(optIn.Telemetry)).ToList();
        var seen = frames.Select(f => f.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return $"Not one frame in the file is a kind this plugin replicates, so the run would carry nothing between "
            + $"the two copies and certify nothing. The plugin opted into: {List(opted)}. The file holds: {List(seen)}.";
    }

    private static IEnumerable<string> Telemetry(ObservedTelemetry telemetry)
    {
        if (telemetry.HasFlag(ObservedTelemetry.Discovered)) yield return SessionDataKinds.Discovered;
        if (telemetry.HasFlag(ObservedTelemetry.Snapshot)) yield return ObservationOptIn.SnapshotKind;
        if (telemetry.HasFlag(ObservedTelemetry.State)) yield return SessionDataKinds.State;
    }

    private static string List(IReadOnlyList<string> values) =>
        values.Count == 0 ? "nothing" : string.Join(", ", values);

    private static async Task GuardAsync(IConnectionMultiplexer connection, string endpoint, ObserveReplayOptions options)
    {
        var db = connection.GetDatabase();
        try
        {
            await db.PingAsync().WaitAsync(options.Timeout);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            throw ObserveReplayException.Usage(
                $"No Redis answered at {endpoint} within {options.Timeout.TotalSeconds:0} seconds.");
        }

        if (options.AllowSharedRedis) return;
        if (await db.SetLengthAsync(ObservationKeys.Instances) == 0 && !HoldsInstanceKeys(connection)) return;
        throw ObserveReplayException.Usage(
            $"{endpoint} already holds observation replication state. This replay writes real observation entries "
            + "under the real keys, adds its instance to the instances set — which shrinks every other instance's "
            + "share — and deletes its instance's stream and checkpoint when it ends. Point it at a throwaway Redis, "
            + "or pass --allow-shared-redis if you mean this one.");
    }

    private static bool HoldsInstanceKeys(IConnectionMultiplexer connection) =>
        connection.GetServers().Any(server => server is { IsConnected: true, IsReplica: false }
            && server.Keys(pattern: ObservationKeys.ScanPattern, pageSize: 1).Any());

    private static async Task PumpAsync(RedisObservationStore store, ObservationInstanceReader reader, Guid instanceId,
        Func<bool> until, ObserveReplayOptions options, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + options.Timeout;
        while (!until())
        {
            var batch = await store.ReadCursorsAsync([instanceId], ct);
            var polledAt = TimeProvider.System.GetTimestamp();
            await reader.PollAsync(batch.Cursors[instanceId], batch.RedisTime, polledAt, ReadBatch, ct);
            if (until()) return;
            if (DateTimeOffset.UtcNow > deadline)
                throw ObserveReplayException.Contract(
                    $"The follower did not receive every observation within {options.Timeout.TotalSeconds:0} seconds.");
            await Task.Delay(options.PollMs, ct);
        }
    }

    private async Task BestEffortAsync(Func<Task> step, TimeSpan timeout, string what)
    {
        try
        {
            await step().WaitAsync(timeout);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not clean up {What}: {Message}", what, ex.Message);
        }
    }

    private static async Task ClearAsync(IConnectionMultiplexer connection, Guid instanceId)
    {
        var db = connection.GetDatabase();
        await db.KeyDeleteAsync(ObservationKeys.All(instanceId));
        await db.SetRemoveAsync(ObservationKeys.Instances, instanceId.ToString("N"));
    }

    private static WorkloadObservationReplicationOptions Tuned(ObserveReplayOptions options) => new()
    {
        BatchIntervalMilliseconds = options.BatchIntervalMs,
        HeartbeatIntervalMilliseconds = options.BatchIntervalMs * 10,
        OpenRetryMilliseconds = options.PollMs,
    };

    private sealed class ObserveMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _meters) meter.Dispose();
            _meters.Clear();
        }
    }

    private sealed class NoSessions : IWorkloadSessionRegistry
    {
        public ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(false);

        public ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<WorkloadSessionInfo?>(null);

        public ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<WorkloadSessionInfo>>([]);

        public ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("A replay registers no session.");

        public ValueTask TouchAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(false);

        public ValueTask<GatewayDispatch> SendCommandAsync(Guid instanceId, AdapterCommand command,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(GatewayDispatch.NoSession);

        public ValueTask<GatewayAwaitOutcome> SendCommandAndAwaitAsync(Guid instanceId, AdapterCommand command,
            TimeSpan timeout, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(GatewayAwaitOutcome.NoSession);

        public ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(false);

        public ValueTask<WorkloadSessionLocality> GetLocalityAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(WorkloadSessionLocality.NoSession);
    }
    private sealed class ReplayRouter(ReplayPlugin plugin) : IPluginDataFrameRouter
    {
        public IAdapterTelemetryIngestor? ResolveIngestor(Guid id) => null;
        public bool IsInstanceLoaded(Guid id) => true;
        public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid id) => null;
        public IAdapterObservationConsumer? ResolveObservationConsumer(Guid id) => plugin;
        public string? GetPluginVersion(Guid id) => null;
        public PluginIncarnation? ResolvePluginIncarnation(Guid id) => new(plugin, 1);
    }

    private sealed class ReplayPlugin(IReevePlugin inner, ObserveRecordingConsumer recorder,
        IAdapterObservationCheckpointSource? checkpoints) : IReevePlugin, IAdapterObservationConsumer, IAdapterObservationCheckpointSource
    {
        public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);
        public PluginHealthReport GetHealth() => inner.GetHealth();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public IReadOnlySet<string> ObservedDataKinds => recorder.ObservedDataKinds;
        public ObservedTelemetry ObservedTelemetry => recorder.ObservedTelemetry;
        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => recorder.ObserveAsync(observation, ct);
        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => recorder.OnObservationGapAsync(gap, ct);

        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            checkpoints!.CreateCheckpointAsync(instance, ct);

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            checkpoints!.RestoreCheckpointAsync(instance, checkpointJson, ct);
    }
}

internal sealed class ObserveReplayException(string message, int exitCode) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    public static ObserveReplayException Usage(string message) => new(message, ObserveExitCodes.Usage);

    public static ObserveReplayException Contract(string message) => new(message, ObserveExitCodes.Contract);
}
