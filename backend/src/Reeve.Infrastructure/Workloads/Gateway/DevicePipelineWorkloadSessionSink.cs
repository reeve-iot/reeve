using Reeve.PluginObservation;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed partial class DevicePipelineWorkloadSessionSink(
    IWorkloadDeviceIngestionResolver resolver,
    IWorkloadDiscoveryCandidateSink candidateSink,
    ILogger<DevicePipelineWorkloadSessionSink> logger,
    IPluginDataFrameRouter router,
    TimeProvider time,
    IWorkloadCommandAwaiter commandAwaiter) : IWorkloadSessionSink
{
    internal static readonly TimeSpan IngestorErrorLogInterval = TimeSpan.FromMinutes(10);

    internal const int MaxUnclaimedDataKindWarnings = 64;
    internal const int MaxUnclaimedDataKindLength = 256;
    private readonly ConcurrentDictionary<Guid, byte> unresolvedWarned = new();

    private readonly ConcurrentDictionary<(Guid InstanceId, string What), byte> ownerStoppedWarned = new();
    private readonly ConcurrentDictionary<Guid, (long Timestamp, long Generation)> ingestorErrorLoggedAt = new();
    private readonly ConcurrentDictionary<Guid, (long Timestamp, long Generation)> ingestorPoolAbsenceLoggedAt = new();
    private readonly Dictionary<Guid, HashSet<string>> unclaimedDataKindWarned = new();
    private readonly HashSet<Guid> unclaimedDataKindSuppressed = new();
    private readonly HashSet<Guid> overlongDataKindWarned = new();
    private readonly object unclaimedDataKindGate = new();
    internal int UnclaimedDataKindWarningCount
    {
        get { lock (unclaimedDataKindGate) return unclaimedDataKindWarned.Values.Sum(kinds => kinds.Count); }
    }

    private async ValueTask<WorkloadIngestionTarget?> ResolveOrWarnAsync(Guid instanceId, string what, CancellationToken cancellationToken)
    {
        var target = await resolver.ResolveTargetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            var sink = await resolver.ResolveAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (sink is not null)
            {
                unresolvedWarned.TryRemove(instanceId, out _);
                return new WorkloadIngestionTarget(sink, Guid.Empty, string.Empty, string.Empty);
            }

            if (unresolvedWarned.TryAdd(instanceId, 0))
            {
                if (await FindStoppedOwnerQuietlyAsync(instanceId, cancellationToken).ConfigureAwait(false) is { } stoppedOwner)
                {
                    logger.LogWarning(
                        "Workload {InstanceId} {What} dropped: its owning plugin instance {ModuleInstanceId} is stopped on this "
                        + "replica. The instance's next start asks the session for a fresh snapshot. Suppressing further "
                        + "warnings for this instance until it resolves.",
                        instanceId, what, stoppedOwner);
                }
                else
                {
                    logger.LogWarning(
                        "Workload {InstanceId} {What} dropped: no owning plugin instance resolved. This should not happen "
                        + "(token is minted after the row persists; a row is revoked before delete) — telemetry for this "
                        + "session is being lost. Suppressing further warnings for this instance until it resolves.",
                        instanceId, what);
                }
            }

            return null;
        }

        unresolvedWarned.TryRemove(instanceId, out _);
        return target;
    }

    private async ValueTask<Guid?> FindStoppedOwnerQuietlyAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            return await resolver.FindStoppedOwnerAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogOwnerStoppedCheckFailed(logger, ex, instanceId);
            return null;
        }
    }

    public async ValueTask OnSnapshotAsync(AdapterSessionStates session, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default)
    {
        var instanceId = session.WorkloadInstanceId;
        var target = await ResolveOrWarnAsync(
            instanceId,
            $"snapshot ({snapshot.Devices.Count} devices, {snapshot.States.Count} states)",
            cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            session.SnapshotGoesTo(null);
            return;
        }

        if (!IsOwnerRunning(target.Value.ModuleInstanceId))
        {
            session.SnapshotGoesTo(null);
            await WarnOwnerNotRunningAsync(instanceId, target.Value.ModuleInstanceId, "snapshot", cancellationToken).ConfigureAwait(false);
            return;
        }

        var ingestor = router.ResolveIngestor(target.Value.ModuleInstanceId);
        session.SnapshotGoesTo(ingestor);

        foreach (var discovered in snapshot.Devices)
        {
            if (TryRouteCandidate(instanceId, discovered))
            {
                continue;
            }

            try
            {
                await DispatchDiscoveredAsync(
                    instanceId, target.Value, ingestor, "snapshot discovery entry", discovered, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogIngestorDispatchError(instanceId, target.Value, "snapshot discovery entry", ex);
            }
        }

        foreach (var state in snapshot.States)
        {
            try
            {
                await DispatchStateAsync(
                    session, target.Value, ingestor, "snapshot state entry", state, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogIngestorDispatchError(instanceId, target.Value, "snapshot state entry", ex);
            }
        }

        LogSnapshotApplied(logger, instanceId, snapshot.Devices.Count, snapshot.States.Count);
    }

    public async ValueTask OnDeviceStateAsync(AdapterSessionStates session, DeviceStateMessage state, CancellationToken cancellationToken = default)
    {
        var instanceId = session.WorkloadInstanceId;
        var target = await ResolveOrWarnAsync(instanceId, "state", cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return;
        }

        if (!IsOwnerRunning(target.Value.ModuleInstanceId))
        {
            await WarnOwnerNotRunningAsync(instanceId, target.Value.ModuleInstanceId, "state", cancellationToken).ConfigureAwait(false);
            return;
        }

        var ingestor = router.ResolveIngestor(target.Value.ModuleInstanceId);
        await DispatchStateAsync(session, target.Value, ingestor, "state", state, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default)
    {
        if (TryRouteCandidate(instanceId, discovered))
        {
            return;
        }

        var target = await ResolveOrWarnAsync(instanceId, "discovery", cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return;
        }

        if (!IsOwnerRunning(target.Value.ModuleInstanceId))
        {
            await WarnOwnerNotRunningAsync(instanceId, target.Value.ModuleInstanceId, "discovery", cancellationToken).ConfigureAwait(false);
            return;
        }

        var ingestor = router.ResolveIngestor(target.Value.ModuleInstanceId);
        await DispatchDiscoveredAsync(instanceId, target.Value, ingestor, "discovery", discovered, cancellationToken).ConfigureAwait(false);
    }

    private bool IsOwnerRunning(Guid pluginInstanceId)
        => router.IsInstanceLoaded(pluginInstanceId);

    private async ValueTask WarnOwnerNotRunningAsync(Guid instanceId, Guid pluginInstanceId, string what, CancellationToken cancellationToken)
    {
        if (!ownerStoppedWarned.TryAdd((instanceId, what), 0))
        {
            return;
        }

        logger.LogWarning(
            "Dropping {What} frames from workload session {WorkloadInstanceId}: its owning plugin instance "
            + "{ModuleInstanceId} is not running, so nothing can interpret them and materializing a device "
            + "here would create an untyped one that no later repair can fix. The adapter's "
            + "snapshot-on-reconnect will re-assert these devices once the instance is running. Suppressing "
            + "further warnings for this session and frame type.",
            what, instanceId, pluginInstanceId);
    }

    public async ValueTask OnDataAsync(Guid instanceId, Reeve.Adapters.Protocol.Session.SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        var dataKind = envelope.DataKind;
        if (string.IsNullOrEmpty(dataKind))
        {
            return;
        }

        var target = await ResolveOrWarnAsync(instanceId, $"data ({dataKind})", cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return;
        }

        var frameIngestor = router.ResolveDataFrameIngestor(target.Value.ModuleInstanceId);
        if (frameIngestor is null)
        {
            await WarnUnclaimedDataKindOnceAsync(instanceId, target.Value.ModuleInstanceId, dataKind, cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (unclaimedDataKindGate)
        {
            if (unclaimedDataKindWarned.TryGetValue(instanceId, out var kinds))
            {
                kinds.Remove(dataKind);
                if (kinds.Count == 0) unclaimedDataKindWarned.Remove(instanceId);
                if (kinds.Count < MaxUnclaimedDataKindWarnings) unclaimedDataKindSuppressed.Remove(instanceId);
            }
        }

        var payloadJson = envelope.Payload?.GetRawText() ?? "null";
        await DispatchAsync(
            instanceId,
            target.Value,
            $"data ({dataKind})",
            ct => frameIngestor.IngestAdapterDataFrameAsync(dataKind, payloadJson, ct),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WarnUnclaimedDataKindOnceAsync(Guid instanceId, Guid pluginInstanceId, string dataKind, CancellationToken cancellationToken)
    {
        if (dataKind.Length > MaxUnclaimedDataKindLength)
        {
            WarnUnclaimedDataKindLimit(instanceId);
            return;
        }

        var shouldWarn = false;
        var shouldSuppress = false;
        lock (unclaimedDataKindGate)
        {
            if (!unclaimedDataKindWarned.TryGetValue(instanceId, out var kinds))
            {
                kinds = new HashSet<string>(StringComparer.Ordinal);
                unclaimedDataKindWarned[instanceId] = kinds;
            }
            if (kinds.Contains(dataKind)) return;
            if (kinds.Count >= MaxUnclaimedDataKindWarnings)
                shouldSuppress = unclaimedDataKindSuppressed.Add(instanceId);
            else
                shouldWarn = kinds.Add(dataKind);
        }
        if (shouldWarn)
        {
            logger.LogWarning(
                "Workload {InstanceId}: DATA frame of plugin-specific kind '{DataKind}' has no IAdapterDataFrameIngestor "
                + "on this replica — the frame is DROPPED. Further frames of this kind are not logged until one is routed.",
                instanceId, dataKind);
        }
        else if (shouldSuppress)
        {
            logger.LogWarning("Workload {InstanceId}: unclaimed DATA kind warning cap reached; suppressing further warnings for this instance.", instanceId);
        }
    }

    private void WarnUnclaimedDataKindLimit(Guid instanceId)
    {
        var shouldSuppress = false;
        lock (unclaimedDataKindGate)
            shouldSuppress = overlongDataKindWarned.Add(instanceId);
        if (shouldSuppress)
            logger.LogWarning("Workload {InstanceId}: over-long unclaimed DATA kind warning suppressed; kind exceeds {MaximumLength} characters.", instanceId, MaxUnclaimedDataKindLength);
    }

    private ValueTask DispatchDiscoveredAsync(
        Guid instanceId,
        WorkloadIngestionTarget target,
        IAdapterTelemetryIngestor? ingestor,
        string frameType,
        DiscoveredDeviceMessage discovered,
        CancellationToken cancellationToken)
        => ingestor is not null
            ? DispatchAsync(instanceId, target, frameType, ct => ingestor.IngestDiscoveredDeviceAsync(discovered, ct), cancellationToken)
            : new ValueTask(ApplyDiscoveredAsync(target.Sink, discovered, cancellationToken));

    private ValueTask DispatchStateAsync(
        AdapterSessionStates session,
        WorkloadIngestionTarget target,
        IAdapterTelemetryIngestor? ingestor,
        string frameType,
        DeviceStateMessage state,
        CancellationToken cancellationToken)
    {
        if (ingestor is null)
        {
            return new ValueTask(ApplyStateAsync(target.Sink, state, cancellationToken));
        }

        if (session.Receiver is not { } receiver)
        {
            NoteStateDropped(session, target.ModuleInstanceId);
            return ValueTask.CompletedTask;
        }

        return DispatchAsync(
            session.WorkloadInstanceId,
            target,
            frameType,
            ct => GiveStateAsync(session, target.ModuleInstanceId, receiver, state, ct),
            cancellationToken);
    }

    private async Task GiveStateAsync(
        AdapterSessionStates session,
        Guid pluginInstanceId,
        IAdapterTelemetryIngestor receiver,
        DeviceStateMessage state,
        CancellationToken cancellationToken)
    {
        try
        {
            await receiver.IngestDeviceStateAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PooledCallFailures.MetAnotherIncarnation(ex))
        {
            NoteStateDropped(session, pluginInstanceId);
        }
    }

    private void NoteStateDropped(AdapterSessionStates session, Guid pluginInstanceId)
    {
        if (!session.NoteDrop())
        {
            return;
        }

        if (session.SnapshotCame)
        {
            LogStatesOfAnotherIncarnation(logger, session.WorkloadInstanceId, pluginInstanceId);
        }
        else
        {
            LogStateBeforeSnapshot(logger, session.WorkloadInstanceId, pluginInstanceId);
        }
    }

    private async ValueTask DispatchAsync(
        Guid instanceId,
        WorkloadIngestionTarget target,
        string frameType,
        Func<CancellationToken, Task> ingest,
        CancellationToken cancellationToken)
    {
        try
        {
            await ingest(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogIngestorDispatchError(instanceId, target, frameType, ex);
        }
    }

    private void LogIngestorDispatchError(Guid instanceId, WorkloadIngestionTarget target, string frameType, Exception ex)
    {
        var poolAbsent = PooledCallFailures.MetPoolAbsence(ex);
        var claimed = TryClaimIngestorErrorLog(
            poolAbsent ? ingestorPoolAbsenceLoggedAt : ingestorErrorLoggedAt,
            target.ModuleInstanceId,
            resolver.LifecycleGenerationOf(target.ModuleInstanceId));
        if (claimed)
        {
            LogIngestorDispatchError(logger, poolAbsent ? LogLevel.Warning : LogLevel.Error, ex, instanceId, frameType, target.ModuleId, target.ModuleInstanceId, IngestorErrorLogInterval);
        }
        else
        {
            LogIngestorDispatchErrorSuppressed(logger, ex, instanceId, frameType, target.ModuleId, target.ModuleInstanceId, IngestorErrorLogInterval);
        }
    }

    private bool TryClaimIngestorErrorLog(ConcurrentDictionary<Guid, (long Timestamp, long Generation)> loggedAt, Guid moduleInstanceId, long generation)
    {
        var now = time.GetTimestamp();
        while (true)
        {
            if (!loggedAt.TryGetValue(moduleInstanceId, out var last))
            {
                if (loggedAt.TryAdd(moduleInstanceId, (now, generation))) return true;
                continue;
            }

            if (generation < last.Generation) return false;
            if (last.Generation == generation && time.GetElapsedTime(last.Timestamp, now) < IngestorErrorLogInterval) return false;
            if (loggedAt.TryUpdate(moduleInstanceId, (now, generation), last)) return true;
        }
    }

    public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default)
    {
        LogHealthObserved(logger, instanceId, health.AdapterType, health.InstanceId, health.Status);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default)
    {
        commandAwaiter.TryComplete(instanceId, response);
        LogCommandResponseObserved(logger, instanceId, response.CorrelationId);
        return ValueTask.CompletedTask;
    }

    private bool TryRouteCandidate(Guid instanceId, DiscoveredDeviceMessage discovered)
    {
        if (!AdapterFrameRouting.TryGetCandidateType(discovered.Capabilities, out var candidateType))
        {
            return false;
        }

        var metadata = discovered.Metadata is { Count: > 0 }
            ? discovered.Metadata.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)
            : new Dictionary<string, object?>();

        var envelope = new DiscoveryCandidateEnvelope(
            Type: candidateType,
            Identifier: discovered.ExternalId,
            Metadata: metadata,
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var accepted = candidateSink.TryEnqueue(envelope);
        LogDiscoveryCandidateRouted(logger, instanceId, candidateType, accepted);
        return true;
    }

    private static Task ApplyDiscoveredAsync(IDeviceEventSink sink, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken)
    {
        var friendlyName = string.IsNullOrWhiteSpace(discovered.FriendlyName) ? discovered.ExternalId : discovered.FriendlyName;
        var typedDevice = new DiscoveredUnknownDevice(discovered.ExternalId, friendlyName, SourceTopic: null);
        return sink.DeviceDiscoveredAsync(typedDevice, cancellationToken);
    }

    private static Task ApplyStateAsync(IDeviceEventSink sink, DeviceStateMessage state, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(state.Telemetry);
        return sink is Plugins.ISourceTimedDeviceStateSink timed
            ? timed.DeviceStateChangedAsync(state.ExternalId, json, state.Timestamp, cancellationToken)
            : sink.DeviceStateChangedAsync(state.ExternalId, json, cancellationToken);
    }

#pragma warning disable SYSLIB1025
    [LoggerMessage(EventId = 8811, EventName = "WorkloadIngestorDispatchError", Message = "Workload {InstanceId} ingestor dispatch of a {FrameType} frame failed for plugin {ModuleId}/{ModuleInstanceId}; frame dropped WITHOUT generic re-feed (single-emission preserved) and the session read-loop continues. Further dispatch errors of this plugin instance are logged at Trace for {Interval}.")]
    private static partial void LogIngestorDispatchError(ILogger logger, LogLevel level, Exception exception, Guid instanceId, string frameType, string moduleId, Guid moduleInstanceId, TimeSpan interval);

    [LoggerMessage(EventId = 8811, EventName = "WorkloadIngestorDispatchError", Level = LogLevel.Trace, Message = "Workload {InstanceId} ingestor dispatch of a {FrameType} frame failed for plugin {ModuleId}/{ModuleInstanceId} (suppressed; an error of this plugin instance was logged at Error less than {Interval} ago).")]
    private static partial void LogIngestorDispatchErrorSuppressed(ILogger logger, Exception exception, Guid instanceId, string frameType, string moduleId, Guid moduleInstanceId, TimeSpan interval);
#pragma warning restore SYSLIB1025

    [LoggerMessage(Level = LogLevel.Information, Message = "The device states of a session of workload {InstanceId} are dropped, because its snapshot did not go to the incarnation of the plugin instance {ModuleInstanceId} that runs now. The start of the instance asks the adapter to reconnect, and its next snapshot carries them. Further states of this session are dropped without a log line.")]
    private static partial void LogStatesOfAnotherIncarnation(ILogger logger, Guid instanceId, Guid moduleInstanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workload {InstanceId} sent a device state before its snapshot, so the plugin instance {ModuleInstanceId} cannot know the device and the state is dropped. An adapter sends its snapshot first in every session. Further states of this session before a snapshot are dropped without a log line.")]
    private static partial void LogStateBeforeSnapshot(ILogger logger, Guid instanceId, Guid moduleInstanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not tell whether the owner of workload {InstanceId} is stopped.")]
    private static partial void LogOwnerStoppedCheckFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} snapshot applied: {DeviceCount} devices, {StateCount} states.")]
    private static partial void LogSnapshotApplied(ILogger logger, Guid instanceId, int deviceCount, int stateCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} health: adapter {AdapterType}/{AdapterInstance} {Status} (session-owned presence; no device write).")]
    private static partial void LogHealthObserved(ILogger logger, Guid instanceId, string adapterType, string adapterInstance, AdapterStatus status);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Workload {InstanceId} command response for {CorrelationId} (no device-pipeline effect; correlation is handled by the response decorator).")]
    private static partial void LogCommandResponseObserved(ILogger logger, Guid instanceId, Guid correlationId);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Workload {InstanceId} discovery candidate (type {Type}) routed to the discovery pipeline (accepted={Accepted}); not materialized.")]
    private static partial void LogDiscoveryCandidateRouted(ILogger logger, Guid instanceId, string type, bool accepted);
}
