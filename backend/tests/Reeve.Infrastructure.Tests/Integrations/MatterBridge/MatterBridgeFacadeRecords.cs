using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Devices;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal static class MatterBridgeFacadeRecords
{
    public static IReadOnlyCollection<DeviceSummary> Of(params TypedDeviceSummaryResponse[] devices) => devices.ToRecords();

    public static DeviceCommandResult Accepted(Guid deviceId) =>
        PluginFacadeRecordMapper.ToRecord(
            new DeviceCommandResponse(Guid.NewGuid(), deviceId, "light.isOn", "Accepted", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
}
