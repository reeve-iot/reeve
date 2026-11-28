using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

internal static class ScanSources
{
    public static IReadOnlyList<DeviceSourceModel> From(IEnumerable<CapabilityAvailabilityDescriptor?> descriptors) =>
        descriptors.Select(descriptor => new DeviceSourceModel(descriptor, (descriptor?.DeviceType ?? DeviceType.Light).ToString(), HostOwned: false)).ToArray();
}
