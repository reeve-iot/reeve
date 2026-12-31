using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class MatterBridgeRemotePublisher(
    InfrastructureTypedDeviceStateFeed states,
    InfrastructureDeviceEventFeed events,
    IWorkloadSessionRegistry sessions,
    IApplicationWorkloadLocator workloads,
    IConfigView<MatterBridgeState> bridgeView,
    IClusterBus bus,
    ReplicaProcessIdentity replica,
    DomainMetrics metrics) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        states.SubscribeCanonical(OnStateAsync);
        events.Subscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        states.UnsubscribeCanonical(OnStateAsync);
        events.Unsubscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    private async Task OnStateAsync(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
        CancellationToken ct)
    {
        if (!MayBeExposed(snapshot.LogicalDeviceId) || !await BridgeIsRemoteAsync(ct).ConfigureAwait(false)) return;
        await bus.PublishAsync(
            ClusterChannels.MatterBridgeLiveState,
            new MatterBridgeLiveState(
                snapshot.LogicalDeviceId, stamp.SourceId, stamp.Version, snapshot.Online, snapshot.CapturedAtUtc, state),
            ct).ConfigureAwait(false);
    }

    private async Task OnEventAsync(DeviceEventSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.EventType == DeviceEventTypeTokens.DialRotated
            || snapshot.Payload.ButtonIndex is not int button
            || !MayBeExposed(snapshot.LogicalDeviceId)
            || !await BridgeIsRemoteAsync(ct).ConfigureAwait(false)) return;
        await bus.PublishAsync(
            ClusterChannels.MatterBridgeButtonPress,
            new MatterBridgeButtonPress(
                snapshot.LogicalDeviceId, button, snapshot.OccurredAtUtc, DeviceEventKey.OfPress(snapshot), replica.Local.ProcessId),
            ct).ConfigureAwait(false);
        metrics.RecordMatterBridgeButtonPress("forwarded");
    }

    private bool MayBeExposed(Guid logicalDeviceId) =>
        bridgeView.TryGet() is not { } bridge || bridge.ExposedDevices.ContainsKey(logicalDeviceId);

    private async ValueTask<bool> BridgeIsRemoteAsync(CancellationToken ct) =>
        workloads.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId) is { } bridge
        && await sessions.LocateAsync(bridge, ct).ConfigureAwait(false) is AdapterSessionLocation.At;
}
