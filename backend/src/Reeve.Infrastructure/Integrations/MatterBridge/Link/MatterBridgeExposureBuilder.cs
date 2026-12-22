using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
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
    MatterBridgeViews views,
    IMatterBridgeLiveStateReader liveStateReader,
    MatterBridgeLinkSequence sequence,
    MatterBridgeStateDelivery delivery)
{
    private readonly object snapshotLock = new();
    private long revision;

    internal async Task<MatterBridgeExposeSnapshot?> BuildAndInstallAsync(CancellationToken ct)
    {
        if (views.Matter.TryGet() is not { } matter
            || views.Devices.TryGet() is not { } deviceState
            || views.Plugins.TryGet() is not { } plugins)
        {
            return null;
        }
        if (matter.Options != options || !MatterBridgeLinkConfig.GrantOf(plugins).Matches(grantState())) return null;

        var nextSequence = sequence.Next();
        var (devices, retained, exposedVisible) = await BuildExposeStateAsync(matter, deviceState, ct).ConfigureAwait(false);
        delivery.InstallGate(exposedVisible);

        long rev;
        lock (snapshotLock)
        {
            rev = ++revision;
        }
        return new MatterBridgeExposeSnapshot(devices, rev, retained.Count == 0 ? null : retained, nextSequence);
    }

    internal async Task<(IReadOnlyList<MatterBridgeExposeDevice> Devices, IReadOnlyList<string> Retained, IReadOnlyDictionary<Guid, DeviceType> ExposedVisible)> BuildExposeStateAsync(
        MatterBridgeState matter, DeviceState deviceState, CancellationToken ct)
    {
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
                || !matter.ExposedDevices.ContainsKey(device.Id))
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
            var exposure = matter.ExposedDevices[device.Id];
            result.Add(MatterBridgeProjection.ToExposeDevice(
                current, exposure.ExportedName, exposure.OnOffKind, content.TryGetValue(device.Id, out var read) ? read.AreaLabels : null, exposure.AppliedAutoOnOffKind));
            exposedVisible[device.Id] = type;
        }

        var retained = new List<string>();
        foreach (var (id, scene) in matter.ExportedScenes.OrderBy(pair => pair.Key))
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
