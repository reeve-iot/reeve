using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal sealed class SummaryDeviceReader(IDeviceReadAccess visible) : IMatterBridgeDeviceReader
{
    public event Action<DeviceIngestViewInvalidation> Outdated
    {
        add { }
        remove { }
    }

    public async Task<IReadOnlyDictionary<Guid, MatterBridgeDeviceContent>> ReadVisibleAsync(
        Guid userId, IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct) =>
        (await visible.GetVisibleDevicesForUserAsync(userId, ct))
            .Where(device => logicalDeviceIds.Contains(device.Id))
            .ToDictionary(device => device.Id, ContentOf);

    private static MatterBridgeDeviceContent ContentOf(DeviceSummary device) => new(
        device.Availability,
        device.CanonicalState,
        device.AvailabilityDescriptor,
        [.. device.UnmappedProperties.Select(property => new CanonicalUnmappedProperty(
            property.Key, Enum.Parse<UnmappedPropertyValueType>(property.ValueType), property.CurrentValue?.ToString(), property.DisplayName))]);
}
