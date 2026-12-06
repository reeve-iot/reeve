using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorMotionReaderTests
{
    [Fact]
    public async Task Readings_include_active_route_and_classify_disabled_or_missing_instances_as_operator_stopped()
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

        var services = new ServiceCollection();
        services.AddScoped(_ => db);
        await using var provider = services.BuildServiceProvider();
        var result = await NewReader(provider)
            .ReadAsync([onlineId, offlineId, disabledId, missingId, onlineDisabledId], CancellationToken.None);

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
    public async Task A_retired_camera_has_no_reading()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var liveId = Guid.NewGuid();
        var retiredId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, liveId, "live-camera", "Live", "Camera", null, DeviceAvailability.Online, now);
        var old = LogicalDeviceTestBuilder.AddLogicalDevice(db, retiredId, "retired-camera", "Retired", "Camera", null, DeviceAvailability.Online, now);
        db.LogicalDevices.Add(LogicalDevice.RehomeSource(old, old.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1)).Target);
        await db.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddScoped(_ => db);
        await using var provider = services.BuildServiceProvider();
        var result = await NewReader(provider)
            .ReadAsync([liveId, retiredId], CancellationToken.None);

        result.Should().ContainKey(liveId);
        result.Should().NotContainKey(retiredId, "a retired camera is nothing to read, not a camera that is failing");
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

        var services = new ServiceCollection();
        services.AddScoped(_ => db);
        await using var provider = services.BuildServiceProvider();
        var result = await NewReader(provider)
            .ReadAsync([mixedId, allDisabledId], CancellationToken.None);

        result[mixedId].OperatorStopped.Should().BeFalse("one source still has an enabled plugin, so its being offline is a fault");
        result[mixedId].Route.Should().BeNull();
        result[allDisabledId].OperatorStopped.Should().BeTrue();
    }

    [Fact]
    public async Task Motion_is_the_gates_counted_stretch_whatever_the_cameras_availability_or_stored_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var countedOnline = Guid.NewGuid();
        var countedOffline = Guid.NewGuid();
        var maskedOrAbsent = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, countedOnline, "counted-online", "A", "Camera", null, DeviceAvailability.Online, now);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, countedOffline, "counted-offline", "B", "Camera", null, DeviceAvailability.Offline, now);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, maskedOrAbsent, "quiet", "C", "Camera", null, DeviceAvailability.Online, now);
        await db.SaveChangesAsync();
        var gate = Substitute.For<ICameraMotionReader>();
        gate.ReadCountedAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<Guid> { countedOnline, countedOffline });

        var result = await ReadAsync(db, gate, [countedOnline, countedOffline, maskedOrAbsent]);

        result[countedOnline].Motion.Should().BeTrue();
        result[countedOffline].Motion.Should().BeTrue("an offline owner does not veto another source's counted motion");
        result[countedOffline].Available.Should().BeFalse("availability still comes from the database");
        result[maskedOrAbsent].Motion.Should().BeFalse();
    }

    public static TheoryData<Exception> RedisFailures => new()
    {
        new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", null, CommandStatus.Unknown),
        new RedisTimeoutException(CommandFlags.None, "slow", CommandStatus.WaitingToBeSent),
        new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "LOADING"),
    };

    [Theory]
    [MemberData(nameof(RedisFailures))]
    public async Task A_redis_failure_leaves_motion_unknown_and_keeps_the_database_facts(Exception failure)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var cameraId = Guid.NewGuid();
        var camera = LogicalDeviceTestBuilder.AddLogicalDevice(db, cameraId, "camera", "A", "Camera", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        var gate = Substitute.For<ICameraMotionReader>();
        gate.ReadCountedAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(failure);

        var result = await ReadAsync(db, gate, [cameraId]);

        result[cameraId].Motion.Should().BeNull();
        result[cameraId].Available.Should().BeTrue();
        result[cameraId].Route.Should().Be(new BabyMonitorCameraRoute(camera.PluginInstanceId!.Value, "camera"));
    }

    private static BabyMonitorMotionReader NewReader(ServiceProvider provider, ICameraMotionReader? gate = null) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), gate ?? Substitute.For<ICameraMotionReader>(), NullLogger<BabyMonitorMotionReader>.Instance);

    private static async Task<IReadOnlyDictionary<Guid, BabyMonitorMotionReading>> ReadAsync(ReeveDbContext db, ICameraMotionReader gate, Guid[] cameras)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => db);
        await using var provider = services.BuildServiceProvider();
        return await NewReader(provider, gate).ReadAsync(cameras, CancellationToken.None);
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
