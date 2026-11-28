using System.Text.Json;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class LogicalDeviceTestBuilder
{
    public static DeviceCurrentState AddDeviceState(
        ReeveDbContext dbContext,
        LogicalDevice device,
        JsonDocument rawPayload,
        DateTimeOffset capturedAtUtc,
        DateTimeOffset lastSeenAtUtc)
    {
        var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var state = new DeviceCurrentState(sourceId, rawPayload, capturedAtUtc, lastSeenAtUtc);
        dbContext.DeviceCurrentStates.Add(state);
        return state;
    }

    public static LogicalDevice AddLogicalDevice(
        ReeveDbContext dbContext,
        Guid id,
        string externalId,
        string friendlyName,
        string deviceType,
        Guid? roomId,
        DeviceAvailability availability,
        DateTimeOffset now,
        Guid? pluginInstanceId = null,
        string? firmwareVersion = null)
    {
        var instanceId = pluginInstanceId ?? DerivePluginInstanceId(id);
        dbContext.SeedPluginInstance(instanceId);

        var source = new DeviceSource(
            instanceId,
            externalId,
            deviceType,
            firmwareVersion,
            now);

        var logicalDevice = new LogicalDevice(id, deviceType, friendlyName, roomId, source, now);
        logicalDevice.RecordSourceHealth(source.Id, MapHealth(availability), now);
        dbContext.LogicalDevices.Add(logicalDevice);
        return logicalDevice;
    }

    private static SourceHealth MapHealth(DeviceAvailability availability)
    {
        return availability switch
        {
            DeviceAvailability.Online => SourceHealth.Online,
            DeviceAvailability.Offline => SourceHealth.Offline,
            DeviceAvailability.Orphaned => SourceHealth.Offline,
            _ => SourceHealth.Degraded
        };
    }

    private static Guid DerivePluginInstanceId(Guid deviceId)
    {
        var bytes = deviceId.ToByteArray();
        bytes[0] ^= 0x5A;
        bytes[15] ^= 0xA5;
        return new Guid(bytes);
    }
}
