using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices;

internal static class DeviceDescriptors
{
    public static CapabilityAvailabilityDescriptor? Of(LogicalDevice device) =>
        WithDeviceOverrides(
            device.ActiveSourceId is null
                ? BestDeclaring(DeviceFacts.Of(device).Sources)?.Descriptor
                : DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson),
            device.ChannelLabels,
            device.CriticalCapabilityKeysJson);

    public static CapabilityAvailabilityDescriptor? Of(DeviceSource source) =>
        ChannelLabelOverrides.Apply(
            DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson),
            source.ChannelLabels);

    public static DeviceSourceFacts? BestDeclaring(IReadOnlyList<DeviceSourceFacts> sources) =>
        sources.Where(source => source.Descriptor is not null).MinBy(source => source.Priority);

    public static CapabilityAvailabilityDescriptor? WithDeviceOverrides(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyCollection<DeviceChannelLabel> channelLabels,
        string? criticalCapabilityKeysJson) =>
        CriticalCapabilityOverrides.Apply(ChannelLabelOverrides.Apply(descriptor, channelLabels), criticalCapabilityKeysJson);
}
