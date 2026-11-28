using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class DeviceSourceModels
{
    public static DeviceSourceModel Of(DeviceSource source, CapabilityAvailabilityDescriptor? descriptor) =>
        new(descriptor, source.DeviceType, source.PluginInstanceId == SeedIds.SystemPluginInstanceId);
}
