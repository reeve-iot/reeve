using Reeve.Application.Plugins;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeExposureBuilder(
    MatterBridgeOptions options,
    Func<PluginGrantTypeState> grantState,
    Func<IDeviceReadAccess> deviceRead,
    IClusterGenerations generations,
    IClusterScopeAccessor scopes,
    IMatterBridgeLiveStateReader liveStateReader,
    MatterBridgeLinkSequence sequence,
    MatterBridgeStateDelivery delivery)
{
    private static readonly string[] OtherTypes =
        [AccessReconciler.Type, DeviceReconciler.Type, PluginGrantConvergence.AggregateType];

    private readonly object snapshotLock = new();
    private long revision;

    internal async Task<MatterBridgeExposeSnapshot?> BuildAndInstallAsync(CancellationToken ct)
    {
        using var scope = scopes.BeginBackground();
        if (generations.TryPin() is not { } pinned) return null;
        var state = pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type);
        if (state.Options != options || !MatterBridgeLinkConfig.GrantKeyStateOf(pinned).Matches(grantState())) return null;

        var nextSequence = sequence.Next();
        var (devices, retained, exposedVisible) = await BuildExposeStateAsync(pinned, ct).ConfigureAwait(false);
        if (!DeferredActivation.ActivateAcrossTypes(
                generations, pinned, MatterBridgeReconciler.Type, OtherTypes, _ => delivery.InstallGate(exposedVisible)))
        {
            return null;
        }

        long rev;
        lock (snapshotLock)
        {
            rev = ++revision;
        }
        return new MatterBridgeExposeSnapshot(devices, rev, retained.Count == 0 ? null : retained, nextSequence);
    }

    internal async Task<(IReadOnlyList<MatterBridgeExposeDevice> Devices, IReadOnlyList<string> Retained, IReadOnlyDictionary<Guid, DeviceType> ExposedVisible)> BuildExposeStateAsync(
        IGeneration pinned, CancellationToken ct)
    {
        var state = pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type);
        var deviceState = pinned.Get<DeviceState>(DeviceReconciler.Type);
        var bridgeUserId = options.BridgeIdentityId!.Value;
        var visible = await deviceRead().GetVisibleDevicesForUserAsync(bridgeUserId, ct).ConfigureAwait(false);

        var result = new List<MatterBridgeExposeDevice>();
        var exposedVisible = new Dictionary<Guid, DeviceType>();
        var exposable = new List<(DeviceSummary Device, DeviceType Type)>();
        foreach (var device in visible)
        {
            if (!deviceState.TryGetRecord(device.Id, out var record) || record.RetiredAtUtc is not null)
            {
                continue;
            }
            if (!Enum.TryParse<DeviceType>(record.DeviceType, ignoreCase: false, out var type)
                || !MatterBridgeProjection.IsEligibleType(type, options.ExposeCoordinators)
                || !state.ExposedDevices.ContainsKey(device.Id))
            {
                continue;
            }
            exposable.Add((device with { FriendlyName = record.FriendlyName, DeviceType = record.DeviceType }, type));
        }

        var content = await liveStateReader.ReadSnapshotContentAsync(exposable.Select(e => e.Device.Id).ToArray(), ct).ConfigureAwait(false);
        foreach (var (device, type) in exposable)
        {
            var current = content.TryGetValue(device.Id, out var fresh)
                ? device with
                {
                    Availability = fresh.Availability,
                    CanonicalState = fresh.CanonicalState,
                    AvailabilityDescriptor = device.AvailabilityDescriptor ?? fresh.Descriptor,
                    UnmappedProperties = device.UnmappedProperties.Count == 0 && fresh.UnmappedProperties is { } props ? props.ToRecords() : device.UnmappedProperties,
                }
                : device;
            var exposure = state.ExposedDevices[device.Id];
            result.Add(MatterBridgeProjection.ToExposeDevice(
                current, exposure.ExportedName, exposure.OnOffKind, content.TryGetValue(device.Id, out var read) ? read.AreaLabels : null, exposure.AppliedAutoOnOffKind));
            exposedVisible[device.Id] = type;
        }

        var retained = new List<string>();
        foreach (var (id, scene) in state.ExportedScenes.OrderBy(pair => pair.Key))
        {
            if (scene.IsEnabled)
            {
                result.Add(MatterBridgeProjection.ToSceneExposeDevice(id, scene.Name));
            }
            else
            {
                retained.Add(id.ToString());
            }
        }

        return (result, retained, exposedVisible);
    }
}
