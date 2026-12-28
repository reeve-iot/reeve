using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using LogicalDeviceChangedEvent = Reeve.Contracts.Devices.LogicalDeviceChangedEvent;
using ContractDeviceCapabilityDto = Reeve.Contracts.Devices.DeviceCapabilityDto;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class PluginDeviceRuntimeServiceAvailabilityPushTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly IDeviceRealtimeNotifier _availability = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly List<DeviceAvailabilityChangedEvent> _pushed = [];

    public PluginDeviceRuntimeServiceAvailabilityPushTests() =>
        _availability.NotifyDeviceAvailabilityChangedAsync(Arg.Do<DeviceAvailabilityChangedEvent>(_pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

    [Fact]
    public async Task A_health_report_that_restores_an_offline_device_publishes_Online_once()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Offline);
        var service = CreateService(db);

        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online, Start.AddMinutes(1));

        _pushed.Should().ContainSingle().Which.Should().Match<DeviceAvailabilityChangedEvent>(
            e => e.DeviceId == deviceId && e.Availability == nameof(DeviceAvailability.Online));
    }

    [Fact]
    public async Task A_health_report_that_takes_an_online_device_offline_publishes_Offline_once()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Online);
        var service = CreateService(db);

        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Offline, Start.AddMinutes(1));

        _pushed.Should().ContainSingle().Which.Availability.Should().Be(nameof(DeviceAvailability.Offline));
    }

    [Fact]
    public async Task A_health_report_that_keeps_the_availability_publishes_nothing()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Online);
        var service = CreateService(db);

        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Degraded, Start.AddMinutes(1));
        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online, Start.AddMinutes(2));

        _pushed.Should().BeEmpty("Online and Degraded are both an available device");
    }

    [Fact]
    public async Task A_deferred_push_carries_the_availability_change_with_the_device_change()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Offline);
        var deferred = new List<Func<CancellationToken, Task>>();
        var logical = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var order = new List<string>();
        logical.NotifyLogicalDeviceChangedAsync(Arg.Do<LogicalDeviceChangedEvent>(_ => order.Add("device")), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        _availability.NotifyDeviceAvailabilityChangedAsync(Arg.Do<DeviceAvailabilityChangedEvent>(_ => order.Add("availability")), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var service = CreateService(db, logical);

        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online, Start.AddMinutes(1), deferred.Add);

        _pushed.Should().BeEmpty("a deferred push is sent by the caller after its commit");
        deferred.Should().HaveCount(2);
        foreach (var push in deferred) await push(CancellationToken.None);
        order.Should().Equal("device", "availability");
    }

    [Fact]
    public async Task The_availability_push_is_stamped_with_the_device_row_so_a_lagging_clock_cannot_date_it_before_the_last_change()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Offline);
        var service = CreateService(db);
        var lastChange = Start.AddHours(1);

        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online, lastChange);

        _pushed.Should().ContainSingle().Which.UpdatedAtUtc.Should().Be(lastChange);
    }

    [Fact]
    public async Task Discovery_of_an_offline_device_reporting_Online_publishes_Online_once()
    {
        using var db = CreateDbContext();
        var (deviceId, _) = await SeedAsync(db, SourceHealth.Offline);
        var service = CreateService(db);

        await service.SyncDiscoveredDeviceAsync(Request(), [], ContractSourceHealth.Online);

        _pushed.Should().ContainSingle().Which.Should().Match<DeviceAvailabilityChangedEvent>(
            e => e.DeviceId == deviceId && e.Availability == nameof(DeviceAvailability.Online));
    }

    [Fact]
    public async Task Discovery_of_an_unchanged_device_publishes_nothing()
    {
        using var db = CreateDbContext();
        await SeedAsync(db, SourceHealth.Online);
        var service = CreateService(db);

        await service.SyncDiscoveredDeviceAsync(Request(), [], ContractSourceHealth.Online);

        _pushed.Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_of_a_new_device_publishes_no_availability_change()
    {
        using var db = CreateDbContext();
        db.PluginInstances.Add(new PluginInstance(_instanceId, "test-plugin", "Test Plugin", true, Start));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        await service.SyncDiscoveredDeviceAsync(Request(), [], ContractSourceHealth.Online);

        _pushed.Should().BeEmpty("a device that did not exist before has no availability to change");
    }

    [Fact]
    public async Task A_drift_check_changes_nothing_and_the_write_that_follows_it_publishes_the_availability_once()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Offline);
        var service = CreateService(db);

        var drifted = await service.ReassertSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online);

        drifted.Should().Be(1);
        _pushed.Should().BeEmpty();
        db.ChangeTracker.Clear();
        (await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId)).Availability
            .Should().Be(DeviceAvailability.Offline, "the check is a read");

        await service.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online, Start.AddMinutes(1));

        _pushed.Should().ContainSingle().Which.Availability.Should().Be(nameof(DeviceAvailability.Online));
    }

    [Fact]
    public async Task A_drift_check_of_a_source_that_matches_the_report_finds_nothing_to_write()
    {
        using var db = CreateDbContext();
        var (deviceId, sourceId) = await SeedAsync(db, SourceHealth.Online);
        var service = CreateService(db);

        var drifted = await service.ReassertSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online);

        drifted.Should().Be(0);
    }

    [Fact]
    public async Task A_rehome_publishes_the_availability_of_a_device_the_move_changed_and_of_no_other()
    {
        using var db = CreateDbContext();
        var (oldDeviceId, _) = await SeedAsync(db, SourceHealth.Offline);
        var (targetDeviceId, _) = await SeedAsync(db, SourceHealth.Online, "ext-2");
        var service = CreateService(db);

        await service.NotifyRehomedAsync(
            oldDeviceId, targetDeviceId, DeviceAvailability.Online, DeviceAvailability.Online);

        _pushed.Should().ContainSingle().Which.Should().Match<DeviceAvailabilityChangedEvent>(
            e => e.DeviceId == oldDeviceId && e.Availability == nameof(DeviceAvailability.Offline));
    }

    [Fact]
    public async Task A_rehome_without_a_previous_availability_publishes_none()
    {
        using var db = CreateDbContext();
        var (oldDeviceId, _) = await SeedAsync(db, SourceHealth.Offline);
        var (targetDeviceId, _) = await SeedAsync(db, SourceHealth.Online, "ext-2");
        var service = CreateService(db);

        await service.NotifyRehomedAsync(oldDeviceId, targetDeviceId);

        _pushed.Should().BeEmpty();
    }

    private PluginDeviceRuntimeDiscoveryRequest Request() => new(
        PluginInstanceId: _instanceId,
        ExternalId: "ext-1",
        SourceUniqueKey: "ext-1",
        DeviceType: "Light",
        FriendlyName: "Lamp",
        FirmwareVersion: null);

    private async Task<(Guid DeviceId, Guid SourceId)> SeedAsync(
        ReeveDbContext db, SourceHealth health, string externalId = "ext-1")
    {
        if (!await db.PluginInstances.AnyAsync(i => i.Id == _instanceId))
            db.PluginInstances.Add(new PluginInstance(_instanceId, "test-plugin", "Test Plugin", true, Start));
        var source = new DeviceSource(_instanceId, externalId, "Light", null, Start);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Start);
        device.RecordSourceHealth(source.Id, health, Start);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        return (device.Id, source.Id);
    }

    private PluginDeviceRuntimeService CreateService(ReeveDbContext db, ILogicalDeviceRealtimeNotifier? logical = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Start.AddMinutes(5));
        return new PluginDeviceRuntimeService(
            db, clock, logical ?? Substitute.For<ILogicalDeviceRealtimeNotifier>(), _availability,
            NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(clock), new FakeLiveDeviceStates());
    }

    private static ReeveDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
}
