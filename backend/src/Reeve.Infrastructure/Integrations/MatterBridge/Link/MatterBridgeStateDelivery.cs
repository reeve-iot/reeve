using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.MatterBridge.Protocol;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeStateDelivery(
    Func<bool> linkActive,
    MatterBridgeLinkSender sender,
    MatterBridgeLinkSequence sequence,
    ILogger logger)
{
    private volatile IReadOnlyDictionary<Guid, DeviceType> exposedVisibleDevices = new Dictionary<Guid, DeviceType>();

    private readonly Lock gateLock = new();

    [SingleNodeState("Resettable per-device content and availability deduplication baseline.")]
    private volatile ConcurrentDictionary<Guid, LastSentState> lastSentStates = new();
    [SingleNodeState("Per-device send gates serialize bridge state delivery on this link owner.")]
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> stateSendGates = new();
    [SingleNodeState("Last state known to have reached the bridge, including deduplicated content.")]
    private readonly ConcurrentDictionary<Guid, HeldState> heldStates = new();
    [SingleNodeState("Avoids re-reading an unchanged database row that has no bridgeable canonical state.")]
    private readonly ConcurrentDictionary<Guid, MatterBridgeLiveStateProbe> unprojectableStates = new();

    private sealed record LastSentState(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> CanonicalState, bool Online);
    private sealed record HeldState(Guid SourceId, long Version, bool Online);

    internal IReadOnlyDictionary<Guid, DeviceType> ExposedVisibleDevices => exposedVisibleDevices;

    internal Guid[] ExposedDeviceIds() => exposedVisibleDevices.Keys.ToArray();

    internal SemaphoreSlim SendGateFor(Guid deviceId) =>
        stateSendGates.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));

    internal bool HoldsProbe(Guid deviceId, MatterBridgeLiveStateProbe probe) =>
        heldStates.TryGetValue(deviceId, out var held)
        && probe.SourceId == held.SourceId
        && probe.Version == held.Version
        && probe.Online == held.Online;

    internal bool IsKnownUnprojectable(Guid deviceId, MatterBridgeLiveStateProbe probe) =>
        unprojectableStates.TryGetValue(deviceId, out var empty) && empty == probe;

    internal void ForgetUnprojectable(Guid deviceId) => unprojectableStates.TryRemove(deviceId, out _);

    internal void RememberUnprojectable(Guid deviceId, MatterBridgeLiveStateProbe probe) => unprojectableStates[deviceId] = probe;

    internal void ResetContentDedupBaseline()
    {
        lastSentStates = new ConcurrentDictionary<Guid, LastSentState>();
    }

    internal void InstallGate(IReadOnlyDictionary<Guid, DeviceType> exposedVisible)
    {
        lock (gateLock)
        {
            foreach (var removed in exposedVisibleDevices.Keys.Except(exposedVisible.Keys).ToArray())
            {
                lastSentStates.TryRemove(removed, out _);
                heldStates.TryRemove(removed, out _);
                unprojectableStates.TryRemove(removed, out _);
            }
            exposedVisibleDevices = exposedVisible;
            lastSentStates = new ConcurrentDictionary<Guid, LastSentState>();
        }
    }

    internal async Task<bool> HandleLiveStateAsync(MatterBridgeLiveState state, CancellationToken ct)
    {
        if (!linkActive() || !exposedVisibleDevices.ContainsKey(state.LogicalDeviceId)) return true;
        var stateGate = SendGateFor(state.LogicalDeviceId);
        await stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!linkActive() || !exposedVisibleDevices.ContainsKey(state.LogicalDeviceId)) return true;
            var sentStates = lastSentStates;
            if (heldStates.TryGetValue(state.LogicalDeviceId, out var held)
                && held.SourceId == state.SourceId && state.StateVersion < held.Version) return true;
            if (sentStates.TryGetValue(state.LogicalDeviceId, out var previous)
                && previous.Online == state.Online
                && CanonicalStateEquality.AreSame(previous.CanonicalState, state.CanonicalState))
            {
                heldStates[state.LogicalDeviceId] = new HeldState(state.SourceId, state.StateVersion, state.Online);
                return true;
            }
            try
            {
                var message = BuildStateMessage(state);
                if (!await sender.SendCommandAsync(MatterBridgeCommandKinds.State, MatterBridgeSessionFrames.CreateStateCommand(message), message, ct).ConfigureAwait(false))
                    return false;
                sentStates[state.LogicalDeviceId] = new LastSentState(state.CanonicalState, state.Online);
                heldStates[state.LogicalDeviceId] = new HeldState(state.SourceId, state.StateVersion, state.Online);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Matter bridge failed to publish state for device {DeviceId}.", state.LogicalDeviceId);
                return false;
            }
        }
        finally { stateGate.Release(); }
    }

    internal MatterBridgeStateMessage BuildStateMessage(MatterBridgeLiveState state)
    {
        var seq = sequence.Next();
        return new MatterBridgeStateMessage(
            LogicalDeviceId: state.LogicalDeviceId.ToString(),
            CanonicalState: state.CanonicalState,
            Timestamp: state.CapturedAtUtc.ToString("O"),
            SequenceNumber: seq,
            Availability: state.Online ? "Online" : "Offline");
    }
}
