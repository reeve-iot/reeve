using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices;

internal static class DeviceDescriptors
{
    public static CapabilityAvailabilityDescriptor? Of(LogicalDevice device) =>
        WithDeviceOverrides(
            DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson),
            device.ChannelLabels,
            device.CriticalCapabilityKeysJson);

    public static CapabilityAvailabilityDescriptor? Of(DeviceSource source) =>
        ChannelLabelOverrides.Apply(
            DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson),
            source.ChannelLabels);

    public static CapabilityAvailabilityDescriptor? WithDeviceOverrides(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyCollection<DeviceChannelLabel> channelLabels,
        string? criticalCapabilityKeysJson) =>
        CriticalCapabilityOverrides.Apply(ChannelLabelOverrides.Apply(descriptor, channelLabels), criticalCapabilityKeysJson);
}
