using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices;

internal static class DeviceDescriptors
{
    public static CapabilityAvailabilityDescriptor? Of(LogicalDevice device) =>
        WithDeviceOverrides(
            device.ActiveSourceId is null
                ? NewestHeardWithDescriptor(DeviceFacts.Of(device).Sources, source => source.StoredCapturedAtUtc)?.Descriptor
                : DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson),
            device.ChannelLabels,
            device.CriticalCapabilityKeysJson);

    public static CapabilityAvailabilityDescriptor? Of(DeviceSource source) =>
        ChannelLabelOverrides.Apply(
            DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson),
            source.ChannelLabels);

    public static DeviceSourceFacts? NewestHeardWithDescriptor(
        IReadOnlyList<DeviceSourceFacts> sources, Func<DeviceSourceFacts, DateTimeOffset?> heardAt) =>
        sources
            .Where(source => source.Descriptor is not null)
            .OrderByDescending(source => heardAt(source) ?? DateTimeOffset.MinValue)
            .ThenBy(source => source.Priority)
            .FirstOrDefault();

    public static CapabilityAvailabilityDescriptor? WithDeviceOverrides(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyCollection<DeviceChannelLabel> channelLabels,
        string? criticalCapabilityKeysJson) =>
        CriticalCapabilityOverrides.Apply(ChannelLabelOverrides.Apply(descriptor, channelLabels), criticalCapabilityKeysJson);
}
