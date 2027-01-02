using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeExposureBuilder(
    MatterBridgeOptions options,
    Func<PluginGrantTypeState> grantState,
    Func<PluginDeviceTypeScope> grantedTypes,
    MatterBridgeConfigViews views,
    IMatterBridgeDeviceReader deviceReader,
    MatterBridgeLinkSequence sequence,
    MatterBridgeStateDelivery delivery)
{
    private readonly object snapshotLock = new();
    private long revision;

    internal async Task<MatterBridgeExposeSnapshot?> BuildAndInstallAsync(CancellationToken ct)
    {
        if (views.Read() is not { } config) return null;
        if (config.Options != options || !config.Grant.Matches(grantState())) return null;

        var nextSequence = sequence.Next();
        var (devices, retained, exposedVisible) = await BuildExposeStateAsync(config, ct).ConfigureAwait(false);
        delivery.InstallGate(exposedVisible);

        long rev;
        lock (snapshotLock)
        {
            rev = ++revision;
        }
        return new MatterBridgeExposeSnapshot(devices, rev, retained.Count == 0 ? null : retained, nextSequence);
    }

    internal async Task<(IReadOnlyList<MatterBridgeExposeDevice> Devices, IReadOnlyList<string> Retained, IReadOnlyDictionary<Guid, DeviceType> ExposedVisible)> BuildExposeStateAsync(
        MatterBridgeConfig config, CancellationToken ct)
    {
        var matter = config.Bridge;
        var scope = grantedTypes();
        var exposable = new List<(Guid Id, string FriendlyName, string? RoomName, DeviceType Type, MatterDeviceExposure Exposure)>();
        foreach (var (id, deviceExposure) in matter.ExposedDevices)
        {
            if (config.Devices.TryGetRecord(id, out var record) && record.RetiredAtUtc is null
                && scope.Admits(record.DeviceType)
                && Enum.TryParse<DeviceType>(record.DeviceType, ignoreCase: false, out var type)
                && MatterBridgeProjection.IsEligibleType(type, options.ExposeCoordinators))
            {
                exposable.Add((id, record.FriendlyName, record.RoomName, type, deviceExposure));
            }
        }

        var visible = await deviceReader.ReadVisibleAsync(
            options.BridgeIdentityId!.Value, [.. exposable.Select(device => device.Id)], ct).ConfigureAwait(false);
        var result = new List<MatterBridgeExposeDevice>();
        var exposedVisible = new Dictionary<Guid, DeviceType>();
        foreach (var (id, friendlyName, roomName, type, deviceExposure) in exposable
            .OrderBy(device => device.FriendlyName, StringComparer.Ordinal).ThenBy(device => device.Id))
        {
            if (!visible.TryGetValue(id, out var content)) continue;
            result.Add(MatterBridgeProjection.ToExposeDevice(id, friendlyName, roomName, type, deviceExposure, content));
            exposedVisible[id] = type;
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
