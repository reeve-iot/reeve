using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeStateDelivery(
    Func<bool> linkActive,
    MatterBridgeLinkSender sender,
    MatterBridgeLinkSequence sequence,
    ILogger logger)
{
    private volatile IReadOnlyDictionary<Guid, DeviceType> exposedVisibleDevices = new Dictionary<Guid, DeviceType>();

    private readonly Lock gateLock = new();

    private volatile ConcurrentDictionary<Guid, LastSentState> lastSentStates = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> stateSendGates = new();
    private readonly ConcurrentDictionary<Guid, HeldState> heldStates = new();

    private sealed record LastSentState(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> CanonicalState, bool Online);
    private sealed record HeldState(Guid SourceId, long Version);

    internal IReadOnlyDictionary<Guid, DeviceType> ExposedVisibleDevices => exposedVisibleDevices;

    internal SemaphoreSlim SendGateFor(Guid deviceId) =>
        stateSendGates.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));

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
            }
            exposedVisibleDevices = exposedVisible;
            lastSentStates = new ConcurrentDictionary<Guid, LastSentState>();
        }
    }

    internal async Task HandleLiveStateAsync(MatterBridgeLiveState state, CancellationToken ct)
    {
        if (!linkActive() || !exposedVisibleDevices.ContainsKey(state.LogicalDeviceId)) return;
        var stateGate = SendGateFor(state.LogicalDeviceId);
        await stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!linkActive() || !exposedVisibleDevices.ContainsKey(state.LogicalDeviceId)) return;
            var sentStates = lastSentStates;
            if (heldStates.TryGetValue(state.LogicalDeviceId, out var held)
                && held.SourceId == state.SourceId && state.StateVersion < held.Version) return;
            if (sentStates.TryGetValue(state.LogicalDeviceId, out var previous)
                && previous.Online == state.Online
                && CanonicalStateEquality.AreSame(previous.CanonicalState, state.CanonicalState))
            {
                heldStates[state.LogicalDeviceId] = new HeldState(state.SourceId, state.StateVersion);
                return;
            }
            try
            {
                var message = BuildStateMessage(state);
                if (!await sender.SendCommandAsync(MatterBridgeCommandKinds.State, MatterBridgeSessionFrames.CreateStateCommand(message), message, ct).ConfigureAwait(false))
                    return;
                sentStates[state.LogicalDeviceId] = new LastSentState(state.CanonicalState, state.Online);
                heldStates[state.LogicalDeviceId] = new HeldState(state.SourceId, state.StateVersion);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Matter bridge failed to publish state for device {DeviceId}.", state.LogicalDeviceId);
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
            Availability: state.Online ? "Online" : "Offline")
        {
            Silent = false,
        };
    }
}
