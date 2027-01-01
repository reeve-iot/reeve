using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class PluginDeviceRuntimeServiceFindByExternalIdTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_source_resolves_to_its_owning_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "cam-1", "Camera", "camera", null, DeviceAvailability.Online, Now, instanceId);
        await db.SaveChangesAsync();
        var sourceId = await db.DeviceSources.AsNoTracking().Where(s => s.ExternalId == "cam-1").Select(s => s.Id).SingleAsync();

        var resolved = await CreateRuntime(db).FindByExternalIdAsync(instanceId, "cam-1");

        resolved.Should().NotBeNull();
        resolved!.LogicalDeviceId.Should().Be(deviceId);
        resolved.DeviceSourceId.Should().Be(sourceId);
    }

    [Fact]
    public async Task A_source_row_without_an_owner_resolves_as_no_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "cam-orphan", "Camera", "camera", null, DeviceAvailability.Online, Now, instanceId);
        await db.SaveChangesAsync();
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlRawAsync("UPDATE core.device_sources SET \"LogicalDeviceId\" = NULL WHERE \"ExternalId\" = 'cam-orphan'"));

        var resolved = await CreateRuntime(db).FindByExternalIdAsync(instanceId, "cam-orphan");

        resolved.Should().BeNull();
    }

    private static PluginDeviceRuntimeService CreateRuntime(Reeve.Infrastructure.Persistence.ReeveDbContext db)
    {
        var clock = new TestClock(Now);
        return new PluginDeviceRuntimeService(db, clock, Substitute.For<ILogicalDeviceRealtimeNotifier>(), new NoOpDeviceRealtimeNotifier(),
            NullLogger<PluginDeviceRuntimeService>.Instance,
            IngestViewCaching.Standalone(clock),
            new FakeLiveDeviceStates());
    }
}
