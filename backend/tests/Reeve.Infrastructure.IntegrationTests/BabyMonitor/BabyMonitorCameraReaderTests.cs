using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorCameraReaderTests
{
    [Fact]
    public async Task A_reading_names_the_active_route_and_a_disabled_or_missing_instance_is_operator_stopped()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var onlineId = Guid.NewGuid();
        var offlineId = Guid.NewGuid();
        var disabledId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        var onlineDisabledId = Guid.NewGuid();
        var online = LogicalDeviceTestBuilder.AddLogicalDevice(db, onlineId, "online-camera", "Online", "Camera", null, DeviceAvailability.Online, now);
        var offline = LogicalDeviceTestBuilder.AddLogicalDevice(db, offlineId, "offline-camera", "Offline", "Camera", null, DeviceAvailability.Offline, now);
        var disabled = LogicalDeviceTestBuilder.AddLogicalDevice(db, disabledId, "disabled-camera", "Disabled", "Camera", null, DeviceAvailability.Offline, now);
        var missing = LogicalDeviceTestBuilder.AddLogicalDevice(db, missingId, "missing-camera", "Missing", "Camera", null, DeviceAvailability.Offline, now);
        var onlineDisabled = LogicalDeviceTestBuilder.AddLogicalDevice(db, onlineDisabledId, "online-disabled-camera", "Online disabled", "Camera", null, DeviceAvailability.Online, now);
        var disabledInstance = db.PluginInstances.Single(item => item.Id == disabled.Sources.Single().PluginInstanceId);
        disabledInstance.SetEnabled(false, now);
        db.PluginInstances.Single(item => item.Id == onlineDisabled.Sources.Single().PluginInstanceId).SetEnabled(false, now);
        db.PluginInstances.Remove(db.PluginInstances.Single(item => item.Id == missing.Sources.Single().PluginInstanceId));
        await db.SaveChangesAsync();

        var result = await ReadAsync(db, onlineId, offlineId, disabledId, missingId, onlineDisabledId);

        result[onlineId].Available.Should().BeTrue();
        result[onlineId].OperatorStopped.Should().BeFalse();
        result[onlineId].Route.Should().Be(new BabyMonitorCameraRoute(online.PluginInstanceId!.Value, "online-camera"));
        result[offlineId].Available.Should().BeFalse();
        result[offlineId].OperatorStopped.Should().BeFalse("an offline camera on an enabled instance is a fault, not an operator stop");
        result[offlineId].Route.Should().BeNull("an offline source is never active");
        result[onlineDisabledId].OperatorStopped.Should().BeTrue();
        result[disabledId].OperatorStopped.Should().BeTrue();
        result[missingId].OperatorStopped.Should().BeTrue();
    }

    [Fact]
    public async Task A_retired_or_unknown_camera_reads_as_gone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var liveId = Guid.NewGuid();
        var retiredId = Guid.NewGuid();
        var unknownId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, liveId, "live-camera", "Live", "Camera", null, DeviceAvailability.Online, now);
        var old = LogicalDeviceTestBuilder.AddLogicalDevice(db, retiredId, "retired-camera", "Retired", "Camera", null, DeviceAvailability.Online, now);
        db.LogicalDevices.Add(LogicalDevice.RehomeSource(old, old.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1)).Target);
        await db.SaveChangesAsync();

        var result = await ReadAsync(db, liveId, retiredId, unknownId);

        result[liveId].Available.Should().BeTrue();
        result[retiredId].Should().Be(BabyMonitorCameraReading.Gone);
        result[unknownId].Should().Be(BabyMonitorCameraReading.Gone);
    }

    [Fact]
    public async Task An_offline_multi_source_camera_is_stopped_only_when_no_source_has_an_enabled_instance()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var mixedId = Guid.NewGuid();
        var allDisabledId = Guid.NewGuid();
        var mixed = AddTwoOfflineSources(db, mixedId, "mixed", now);
        var allDisabled = AddTwoOfflineSources(db, allDisabledId, "all-disabled", now);
        db.PluginInstances.Single(item => item.Id == mixed.Sources.First().PluginInstanceId).SetEnabled(false, now);
        foreach (var source in allDisabled.Sources)
            db.PluginInstances.Single(item => item.Id == source.PluginInstanceId).SetEnabled(false, now);
        await db.SaveChangesAsync();

        var result = await ReadAsync(db, mixedId, allDisabledId);

        result[mixedId].OperatorStopped.Should().BeFalse("one source still has an enabled plugin, so its being offline is a fault");
        result[mixedId].Route.Should().BeNull();
        result[allDisabledId].OperatorStopped.Should().BeTrue();
    }

    private static async Task<IReadOnlyDictionary<Guid, BabyMonitorCameraReading>> ReadAsync(ReeveDbContext db, params Guid[] cameras)
    {
        var reader = new BabyMonitorCameraReader(ScopeFactoryForTests.Handing(db));
        var readings = new Dictionary<Guid, BabyMonitorCameraReading>();
        foreach (var camera in cameras)
        {
            readings[camera] = await reader.ReadAsync(camera, CancellationToken.None);
        }

        return readings;
    }

    private static LogicalDevice AddTwoOfflineSources(ReeveDbContext db, Guid id, string externalId, DateTimeOffset now)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, id, externalId, externalId, "Camera", null, DeviceAvailability.Offline, now);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var second = new DeviceSource(instanceId, externalId + "-2", "Camera", null, now);
        device.AttachSource(second, now);
        db.Entry(second).State = EntityState.Added;
        device.RecordSourceHealth(second.Id, SourceHealth.Offline, now);
        return device;
    }
}
