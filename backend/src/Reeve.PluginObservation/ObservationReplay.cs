using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;

namespace Reeve.PluginObservation;

public static class ObservationReplay
{
    public static async Task<ObservationReplayReport> RunAsync(string pluginPath, Guid instanceId,
        IReadOnlyList<ReplayFrame> frames, TimeSpan observerTimeout, ILogger logger, CancellationToken ct)
    {
        var owner = ReplayPluginCopy.Load(pluginPath, "owner", instanceId, logger, follower: false);
        ReplayPluginCopy follower;
        try
        {
            follower = ReplayPluginCopy.Load(pluginPath, "follower", instanceId, logger, follower: true);
        }
        catch
        {
            await owner.DisposeAsync();
            throw;
        }

        await using (owner)
        await using (follower)
        {
            if (owner.Checkpoints is null || follower.Checkpoints is null)
                throw ObservationReplayException.Unusable(
                    $"{owner.PluginTypeId} does not implement {nameof(IAdapterObservationCheckpointSource)}: without it there is no state to compare against the owner's, and no way for a replica to close a gap.");

            var replicated = Replicated.Of(owner.Consumer);
            if (!replicated.SameAs(Replicated.Of(follower.Consumer)))
                throw ObservationReplayException.Unusable(
                    "The two copies of the plugin opt into different frames, so no replica would ever be replicated to.");

            var replicable = frames.Count(frame => replicated.KindOf(frame) is not null);
            if (replicable == 0) throw ObservationReplayException.Unusable(replicated.NothingToReplicate(frames));

            return await RunAsync(owner, follower, instanceId, frames, replicated, observerTimeout, logger, ct);
        }
    }

    private static async Task<ObservationReplayReport> RunAsync(ReplayPluginCopy owner, ReplayPluginCopy follower,
        Guid instanceId, IReadOnlyList<ReplayFrame> frames, Replicated replicated, TimeSpan observerTimeout,
        ILogger logger, CancellationToken ct)
    {
        var instance = new WorkloadInstanceRef(instanceId, owner.PluginTypeId);
        var recorder = new ObserveRecordingConsumer(follower.Consumer);
        var baseline = (await owner.Checkpoints!.CreateCheckpointAsync(instance, ct))?.Json;

        await ObserveWithinAsync(
            applying => recorder.OnObservationGapAsync(new AdapterObservationGap(instance, ObservationGapReason.ColdStart), applying),
            "the cold-start gap", observerTimeout, logger, ct);

        var sessionId = Guid.NewGuid();
        var sequence = 0L;
        foreach (var frame in frames)
        {
            await IngestAsync(owner, frame, logger, ct);
            if (replicated.KindOf(frame) is not { } kind) continue;
            var observation = new AdapterObservation(instance, sessionId, ++sequence, kind, frame.PayloadJson,
                frame.MessageId, DateTimeOffset.FromUnixTimeMilliseconds(frame.ReceivedAtMs));
            await DeliverAsync(recorder, observation, observerTimeout, logger, ct);
        }

        var ownerState = (await owner.Checkpoints!.CreateCheckpointAsync(instance, ct))?.Json;
        var followerState = (await follower.Checkpoints!.CreateCheckpointAsync(instance, ct))?.Json;
        if (ownerState is null && followerState is null)
            throw ObservationReplayException.Unusable("Neither copy published a checkpoint, so there is no state to compare.");
        logger.LogDebug("Owner checkpoint {Owner}; follower checkpoint {Follower}.", ownerState, followerState);

        var problem = ObserveCheckpoints.Problem(baseline, ownerState, followerState);
        var difference = problem is null
            ? JsonStructuralDiff.FirstDifference(ObserveCheckpoints.Parse(ownerState), ObserveCheckpoints.Parse(followerState))
            : null;
        return new ObservationReplayReport(owner.PluginTypeId, frames.Count, (int)sequence, recorder.Observations,
            recorder.Failed, follower.Host.Effects.First, difference, problem);
    }

    private static async Task IngestAsync(ReplayPluginCopy owner, ReplayFrame frame, ILogger logger, CancellationToken ct)
    {
        try
        {
            await RouteToOwnerAsync(owner, frame, logger, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The owner's ingestor threw handling frame {MessageId} of kind {Kind}; keeping the run.",
                frame.MessageId, frame.Kind);
        }
    }

    private static async Task RouteToOwnerAsync(ReplayPluginCopy owner, ReplayFrame frame, ILogger logger,
        CancellationToken ct)
    {
        var snapshot = string.Equals(frame.Kind, ObservedFrameRule.SnapshotKind, StringComparison.Ordinal);
        var type = snapshot ? SessionFrameType.Snapshot : SessionFrameType.Data;
        var envelope = new SessionEnvelope(frame.MessageId, type, PayloadOf(frame), snapshot ? null : frame.Kind);
        var telemetry = owner.TelemetryIngestor;
        switch (AdapterFrameRouting.Of(type, envelope.DataKind))
        {
            case AdapterFrameRoute.PrivateData when owner.DataFrameIngestor is { } dataFrames:
                await dataFrames.IngestAdapterDataFrameAsync(frame.Kind, frame.PayloadJson, ct);
                break;
            case AdapterFrameRoute.State when telemetry is not null
                && SessionProtocol.TryReadPayload<DeviceStateMessage>(envelope) is { IsSuccess: true, Payload: { ExternalId.Length: > 0 } state }:
                await telemetry.IngestDeviceStateAsync(state, ct);
                break;
            case AdapterFrameRoute.Discovered when telemetry is not null
                && SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(envelope) is { IsSuccess: true, Payload: { ExternalId.Length: > 0 } discovered }:
                if (!IsCandidate(discovered)) await telemetry.IngestDiscoveredDeviceAsync(discovered, ct);
                break;
            case AdapterFrameRoute.Snapshot when telemetry is not null
                && SessionProtocol.TryReadPayload<SnapshotPayload>(envelope) is { IsSuccess: true, Payload: { } entries }:
                await IngestSnapshotAsync(telemetry, entries, logger, ct);
                break;
        }
    }

    private static async Task IngestSnapshotAsync(IAdapterTelemetryIngestor telemetry, SnapshotPayload snapshot,
        ILogger logger, CancellationToken ct)
    {
        foreach (var discovered in (snapshot.Devices ?? []).Where(d => !IsCandidate(d)))
            await EntryAsync(() => telemetry.IngestDiscoveredDeviceAsync(discovered, ct), logger, ct);
        foreach (var state in snapshot.States ?? [])
            await EntryAsync(() => telemetry.IngestDeviceStateAsync(state, ct), logger, ct);
    }

    private static bool IsCandidate(DiscoveredDeviceMessage discovered) =>
        AdapterFrameRouting.TryGetCandidateType(discovered.Capabilities, out _);

    private static async Task EntryAsync(Func<Task> ingest, ILogger logger, CancellationToken ct)
    {
        try
        {
            await ingest();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The owner's ingestor threw on a snapshot entry; keeping the run.");
        }
    }

    private static JsonElement? PayloadOf(ReplayFrame frame)
    {
        try
        {
            using var document = JsonDocument.Parse(frame.PayloadJson);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Task DeliverAsync(ObserveRecordingConsumer recorder, AdapterObservation observation,
        TimeSpan observerTimeout, ILogger logger, CancellationToken ct) =>
        ObserveWithinAsync(applying => recorder.ObserveAsync(observation, applying), $"frame {observation.MessageId}",
            observerTimeout, logger, ct);

    private static async Task CallAsync(Func<CancellationToken, ValueTask> call, CancellationToken token) =>
        await call(token);

    private static async Task ObserveWithinAsync(Func<CancellationToken, ValueTask> call, string what,
        TimeSpan observerTimeout, ILogger logger, CancellationToken ct)
    {
        using var applying = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var applied = CallAsync(call, applying.Token);
        try
        {
            await applied.WaitAsync(observerTimeout, ct);
        }
        catch (TimeoutException) when (!applied.IsCompleted)
        {
            await applying.CancelAsync();
            throw ObservationReplayException.Violation(
                $"The follower did not apply every observation within {observerTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "The follower's observer threw on {What}: {Message}", what, ex.Message);
        }
    }

    private sealed class Replicated(IReadOnlySet<string> dataKinds, ObservedTelemetry telemetry)
    {
        private IReadOnlySet<string> DataKinds => dataKinds;

        private ObservedTelemetry Telemetry => telemetry;

        public static Replicated Of(IAdapterObservationConsumer consumer) =>
            new(ObservedFrameRule.DataKindsOf(consumer.ObservedDataKinds), consumer.ObservedTelemetry);

        public bool SameAs(Replicated other) => telemetry == other.Telemetry && dataKinds.SetEquals(other.DataKinds);

        public string? KindOf(ReplayFrame frame)
        {
            var snapshot = string.Equals(frame.Kind, ObservedFrameRule.SnapshotKind, StringComparison.Ordinal);
            return ObservedFrameRule.KindOf(snapshot ? SessionFrameType.Snapshot : SessionFrameType.Data,
                snapshot ? null : frame.Kind, dataKinds, telemetry);
        }

        public string NothingToReplicate(IReadOnlyList<ReplayFrame> frames)
        {
            var opted = dataKinds.Order(StringComparer.Ordinal).Concat(TelemetryKinds()).ToList();
            var seen = frames.Select(f => f.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            return $"Not one frame in the file is a kind this plugin replicates, so the run would carry nothing between "
                + $"the two copies and certify nothing. The plugin opted into: {List(opted)}. The file holds: {List(seen)}.";
        }

        private IEnumerable<string> TelemetryKinds()
        {
            if (telemetry.HasFlag(ObservedTelemetry.Discovered)) yield return SessionDataKinds.Discovered;
            if (telemetry.HasFlag(ObservedTelemetry.Snapshot)) yield return ObservedFrameRule.SnapshotKind;
            if (telemetry.HasFlag(ObservedTelemetry.State)) yield return SessionDataKinds.State;
        }

        private static string List(IReadOnlyList<string> values) =>
            values.Count == 0 ? "nothing" : string.Join(", ", values);
    }
}
