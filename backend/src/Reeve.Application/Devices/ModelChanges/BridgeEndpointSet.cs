using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

public enum BridgeEndpointKind { Single, Channel, Button }

public sealed record BridgeEndpoint(BridgeEndpointKind Kind, string? CapabilityKey, int Number, bool? Controllable);

public static class BridgeEndpointSet
{
    public static string? FanOutKey(DeviceType type) => type switch
    {
        DeviceType.Switch => "switch.channels",
        DeviceType.Outlet => "outlet.channels",
        DeviceType.SceneController => "scenecontroller.channels",
        _ => null,
    };

    public static IReadOnlyDictionary<string, BridgeEndpoint> Of(CapabilityAvailabilityDescriptor descriptor, Guid deviceId)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var root = $"dev-{deviceId:N}";
        var endpoints = new Dictionary<string, BridgeEndpoint>(StringComparer.Ordinal);
        var key = FanOutKey(descriptor.DeviceType);
        if (key is null)
        {
            if (HasSingleEndpoint(descriptor)) endpoints[root] = new(BridgeEndpointKind.Single, null, 0, null);
            return endpoints;
        }
        var capability = descriptor.Capabilities.FirstOrDefault(c => c.Key == key);
        var channels = Declared(capability);
        if (descriptor.DeviceType == DeviceType.SceneController)
        {
            foreach (var number in channels.Count > 0 ? channels.Select(c => c.Number) : [0])
                endpoints[$"{root}-b{number}"] = new(BridgeEndpointKind.Button, key, number, null);
            return endpoints;
        }
        if (channels.Count == 0) endpoints[$"{root}-ch0"] = new(BridgeEndpointKind.Channel, key, 0, false);
        foreach (var channel in channels)
            endpoints[$"{root}-ch{channel.Number}"] = new(BridgeEndpointKind.Channel, key, channel.Number, capability!.Controllable && channel.Controllable);
        return endpoints;
    }

    private static bool HasSingleEndpoint(CapabilityAvailabilityDescriptor descriptor) => descriptor.DeviceType switch
    {
        DeviceType.Unknown => false,
        DeviceType.Light => descriptor.Capabilities.Any(c => c.Key == "light.isOn"),
        DeviceType.Sensor or DeviceType.Coordinator => descriptor.Capabilities.Count > 0,
        _ => true,
    };

    public static IReadOnlyList<ChannelDeclaration> Declared(CapabilityAvailability? capability)
    {
        if (capability is null) return [];
        var channels = capability.Channels is { Count: > 0 } declared ? declared
            : (capability.ChannelLabels ?? []).Select(l => new ChannelDeclaration(l.Index, null, l.Label, capability.Controllable)).ToArray();
        return channels.DistinctBy(c => c.Number).ToArray();
    }
}
