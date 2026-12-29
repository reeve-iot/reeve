using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Household;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class HouseholdServiceTests
{
    private static HouseholdService CreateService(
        ReeveDbContext dbContext,
        TestClock clock,
        IAuthorizationService? authService = null,
        ICurrentUserAccessor? caller = null)
    {
        authService ??= Substitute.For<IAuthorizationService>().SeeingEveryDevice();
        return new HouseholdService(dbContext, authService, clock, Options.Create(new BabyMonitorOptions()), TestSessionLoss.None(), HomeConfigs.Over(dbContext), caller ?? TestDeviceAccess.SessionCaller(), new FakeLiveDeviceStates());
    }

    private static HouseholdService CreateServiceWithNotifier(
        ReeveDbContext dbContext,
        TestClock clock,
        IDeviceRealtimeNotifier notifier,
        IAuthorizationService? authService = null,
        AutomationFreshnessOptions? freshness = null)
    {
        authService ??= Substitute.For<IAuthorizationService>().SeeingEveryDevice();
        return new HouseholdService(
            dbContext, authService, clock, Options.Create(new BabyMonitorOptions()), TestSessionLoss.None(), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new FakeLiveDeviceStates(), notifier,
            freshness is null ? null : Options.Create(freshness));
    }

    [Fact]
    public async Task Home_settings_and_location_writes_announce_the_home_with_their_save()
    {
        var changes = Substitute.For<IConfigChanges>();
        using var dbContext = WatchedDbContext.Create(nameof(Home_settings_and_location_writes_announce_the_home_with_their_save), changes);
        dbContext.SeedHome(SeedIds.HomeId);
        changes.ClearReceivedCalls();
        var service = new HouseholdService(
            dbContext, Substitute.For<IAuthorizationService>(), new TestClock(DateTimeOffset.UtcNow),
            Options.Create(new BabyMonitorOptions()), TestSessionLoss.None(), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new FakeLiveDeviceStates());

        await service.UpdateHomeSettingsAsync(Guid.NewGuid(), new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 150));
        await service.UpdateHomeLocationAsync(Guid.NewGuid(), new UpdateHomeLocationRequest(40.7, -74.0, 80));

        await changes.Received(2).PublishAsync(ConfigGroup.Home, Arg.Any<CancellationToken>());
        HomeConfigs.Read(dbContext).Should().BeEquivalentTo(new Reeve.Application.Configuration.HomeConfig(
            "Primary Home", 40.7, -74.0, 80, "Europe/Warsaw", null, null));
    }

    [Fact]
    public async Task A_managed_home_is_answered_from_the_declared_record_and_refuses_both_writes()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_managed_home_is_answered_from_the_declared_record_and_refuses_both_writes));
        dbContext.SeedHome(SeedIds.HomeId);
        var declared = new Reeve.Application.Configuration.HomeConfig("Cabin", 52.2, 21.0, 250, "America/New_York", "en-US", "USD");
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyCollection<string>)[Reeve.Domain.Permissions.PermissionCodes.HomeManage]);
        var service = new HouseholdService(
            dbContext, authorization, new TestClock(DateTimeOffset.UtcNow),
            Options.Create(new BabyMonitorOptions()), TestSessionLoss.None(), HomeConfigs.Managed(declared), TestDeviceAccess.SessionCaller(), new FakeLiveDeviceStates());

        var home = await service.GetHomeAsync(Guid.NewGuid());
        var settings = () => service.UpdateHomeSettingsAsync(Guid.NewGuid(), new UpdateHomeSettingsRequest("Europe/Warsaw", 1, 2, 150));
        var location = () => service.UpdateHomeLocationAsync(Guid.NewGuid(), new UpdateHomeLocationRequest(1, 2, 80));

        home.Id.Should().Be(SeedIds.HomeId);
        (home.Name, home.Latitude, home.Longitude, home.RadiusMeters, home.TimeZoneId, home.Locale, home.Currency)
            .Should().Be(("Cabin", 52.2, 21.0, 250d, "America/New_York", "en-US", "USD"));
        await settings.Should().ThrowAsync<Reeve.Application.Configuration.FeatureManagedException>();
        await location.Should().ThrowAsync<Reeve.Application.Configuration.FeatureManagedException>();
    }

    [Fact]
    public async Task GetRoomsAsync_returns_rooms_ordered_by_sort_order()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetRoomsAsync_returns_rooms_ordered_by_sort_order));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        dbContext.Rooms.AddRange(
            new Room(Guid.NewGuid(), SeedIds.HomeId, "Bedroom", 2, null, clock.UtcNow),
            new Room(Guid.NewGuid(), SeedIds.HomeId, "Living Room", 1, null, clock.UtcNow),
            new Room(Guid.NewGuid(), SeedIds.HomeId, "Kitchen", 3, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var result = await service.GetRoomsAsync(userId);

        result.Should().HaveCount(3);
        result.First().Name.Should().Be("Living Room");
        result.Last().Name.Should().Be("Kitchen");
    }

    [Fact]
    public async Task GetRoomsAsync_includes_device_count_per_room()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetRoomsAsync_includes_device_count_per_room));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var roomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Hall", 1, null, clock.UtcNow));

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xCCCC0001",
            "Hall Sensor",
            "Sensor",
            roomId,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetRoomsAsync(userId);

        result.Should().ContainSingle(r => r.Name == "Hall" && r.DeviceCount == 1);
    }

    [Fact]
    public async Task CreateRoomAsync_creates_and_returns_room()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRoomAsync_creates_and_returns_room));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var result = await service.CreateRoomAsync(userId, new CreateRoomRequest("New Room", 5, "home"));

        result.Name.Should().Be("New Room");
        result.SortOrder.Should().Be(5);
        result.Icon.Should().Be("home");
        result.DeviceCount.Should().Be(0);
        dbContext.Rooms.Should().ContainSingle(r => r.Name == "New Room");
    }

    [Fact]
    public async Task CreateRoomAsync_throws_when_room_name_already_exists()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRoomAsync_throws_when_room_name_already_exists));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        dbContext.Rooms.Add(new Room(Guid.NewGuid(), SeedIds.HomeId, "Duplicate", 1, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var action = async () => await service.CreateRoomAsync(userId, new CreateRoomRequest("Duplicate", 2, null));

        await action.Should().ThrowAsync<DuplicateResourceException>();
    }

    [Fact]
    public async Task UpdateRoomAsync_throws_not_found_when_room_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRoomAsync_throws_not_found_when_room_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var action = async () => await service.UpdateRoomAsync(userId, Guid.NewGuid(), new UpdateRoomRequest("Updated", 1, null));

        await action.Should().ThrowAsync<RoomNotFoundException>();
    }

    [Fact]
    public async Task UpdateRoomAsync_updates_room_metadata()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRoomAsync_updates_room_metadata));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var roomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Old Name", 1, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateRoomAsync(userId, roomId, new UpdateRoomRequest("New Name", 10, "bed"));

        result.Name.Should().Be("New Name");
        result.SortOrder.Should().Be(10);
        result.Icon.Should().Be("bed");
    }

    [Fact]
    public async Task UpdateRoomAsync_throws_when_renaming_to_existing_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRoomAsync_throws_when_renaming_to_existing_name));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var roomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Room A", 1, null, clock.UtcNow));
        dbContext.Rooms.Add(new Room(Guid.NewGuid(), SeedIds.HomeId, "Room B", 2, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var action = async () => await service.UpdateRoomAsync(userId, roomId, new UpdateRoomRequest("Room B", 1, null));

        await action.Should().ThrowAsync<DuplicateResourceException>();
    }

    [Fact]
    public async Task DeleteRoomAsync_removes_the_room_unassigns_its_devices_and_meters_and_audits_it()
    {
        var dbName = nameof(DeleteRoomAsync_removes_the_room_unassigns_its_devices_and_meters_and_audits_it);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var roomId = Guid.NewGuid();
        var otherRoomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Spare", 1, null, clock.UtcNow));
        dbContext.Rooms.Add(new Room(otherRoomId, SeedIds.HomeId, "Kitchen", 2, null, clock.UtcNow));
        var inRoom = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xCCCC0101", "Spare lamp", "Light", roomId, DeviceAvailability.Online, clock.UtcNow);
        var elsewhere = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xCCCC0102", "Kitchen lamp", "Light", otherRoomId, DeviceAvailability.Online, clock.UtcNow);
        var meterId = Guid.NewGuid();
        dbContext.UtilityMeters.Add(new UtilityMeter(
            meterId, "Spare power", Reeve.Domain.Entities.UtilityType.Electricity, inRoom.Id, "power", "W",
            Reeve.Domain.Entities.MeasurementKind.CumulativeCounter, roomId, null, true, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();
        clock.UtcNow = clock.UtcNow.AddMinutes(1);

        await service.DeleteRoomAsync(userId, roomId);

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.Rooms.Select(room => room.Id).ToListAsync()).Should().Equal(otherRoomId);
        var devices = await fresh.LogicalDevices.ToDictionaryAsync(device => device.Id);
        devices[inRoom.Id].RoomId.Should().BeNull();
        devices[inRoom.Id].UpdatedAtUtc.Should().Be(clock.UtcNow);
        devices[elsewhere.Id].RoomId.Should().Be(otherRoomId);
        (await fresh.UtilityMeters.SingleAsync(meter => meter.Id == meterId)).LocationId.Should().BeNull();
        (await fresh.AuditEntries.SingleAsync(entry => entry.EventType == "rooms.deleted")).UserId.Should().Be(userId);
    }

    [Fact]
    public async Task DeleteRoomAsync_throws_not_found_for_an_unknown_room_and_refuses_without_rooms_manage()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteRoomAsync_throws_not_found_for_an_unknown_room_and_refuses_without_rooms_manage));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Spare", 1, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        var denying = Substitute.For<IAuthorizationService>();
        denying.EnsurePermissionAsync(userId, Reeve.Domain.Permissions.PermissionCodes.RoomsManage, Arg.Any<CancellationToken>())
            .ThrowsAsync(new UnauthorizedAccessException());

        var unknown = () => CreateService(dbContext, clock).DeleteRoomAsync(userId, Guid.NewGuid());
        var refused = () => CreateService(dbContext, clock, denying).DeleteRoomAsync(userId, roomId);

        await unknown.Should().ThrowAsync<RoomNotFoundException>();
        await refused.Should().ThrowAsync<UnauthorizedAccessException>();
        (await dbContext.Rooms.AnyAsync(room => room.Id == roomId)).Should().BeTrue();
    }

    [Fact]
    public async Task UpdateDeviceAssignmentAsync_throws_not_found_when_device_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceAssignmentAsync_throws_not_found_when_device_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var action = async () => await service.UpdateDeviceAssignmentAsync(
            userId, Guid.NewGuid(), new UpdateDeviceAssignmentRequest(null));

        await action.Should().ThrowAsync<Reeve.Application.Devices.DeviceNotFoundException>();
    }

    [Fact]
    public async Task UpdateDeviceAssignmentAsync_throws_not_found_when_room_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceAssignmentAsync_throws_not_found_when_room_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xCCCC0002",
            "Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var action = async () => await service.UpdateDeviceAssignmentAsync(
            userId, device.Id, new UpdateDeviceAssignmentRequest(Guid.NewGuid()));

        await action.Should().ThrowAsync<RoomNotFoundException>();
    }

    [Fact]
    public async Task UpdateDeviceAssignmentAsync_assigns_device_to_room()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceAssignmentAsync_assigns_device_to_room));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var roomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Lounge", 1, null, clock.UtcNow));

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xCCCC0003",
            "Smart Bulb",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceAssignmentAsync(userId, device.Id, new UpdateDeviceAssignmentRequest(roomId));

        result.RoomId.Should().Be(roomId);
        result.DeviceId.Should().Be(device.Id);
    }

    [Fact]
    public async Task UpdateDeviceAssignmentAsync_unassigns_device_from_room()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceAssignmentAsync_unassigns_device_from_room));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var roomId = Guid.NewGuid();
        dbContext.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Study", 1, null, clock.UtcNow));

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xCCCC0004",
            "Desk Lamp",
            "Light",
            roomId,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceAssignmentAsync(userId, device.Id, new UpdateDeviceAssignmentRequest(null));

        result.RoomId.Should().BeNull();
    }

    [Fact]
    public async Task Device_assignment_and_metadata_writes_refuse_a_hidden_device_and_one_outside_the_token_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Device_assignment_and_metadata_writes_refuse_a_hidden_device_and_one_outside_the_token_scope));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var hidden = LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, Guid.NewGuid(), "0xCCCC0101", "Hidden Lock", "Lock", null, DeviceAvailability.Online, clock.UtcNow);
        var outOfScope = LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, Guid.NewGuid(), "0xCCCC0102", "Garage Door", "Cover", null, DeviceAvailability.Online, clock.UtcNow);
        var inScope = LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, Guid.NewGuid(), "0xCCCC0103", "Desk Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var authorization = Substitute.For<IAuthorizationService>().SeeingEveryDevice();
        authorization.GetEffectiveDeviceAccessAsync(userId, hidden.Id, Arg.Any<CancellationToken>())
            .Returns(new EffectiveDeviceAccessResponse(hidden.Id, false, false, "HiddenOverride", "Hidden"));
        var token = new System.Security.Claims.ClaimsPrincipal();
        authorization.IsDeviceWithinPatScopeAsync(token, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Guid>(1) != outOfScope.Id);
        var caller = Substitute.For<ICurrentUserAccessor>();
        caller.Principal.Returns(token);
        var service = CreateService(dbContext, clock, authorization, caller);

        foreach (var refused in new[] { hidden.Id, outOfScope.Id })
        {
            await service.Invoking(s => s.UpdateDeviceAssignmentAsync(userId, refused, new UpdateDeviceAssignmentRequest(null)))
                .Should().ThrowAsync<DeviceNotFoundException>();
            await service.Invoking(s => s.UpdateDeviceMetadataAsync(userId, refused, new UpdateDeviceMetadataRequest("Renamed", null)))
                .Should().ThrowAsync<DeviceNotFoundException>();
        }

        (await service.UpdateDeviceMetadataAsync(userId, inScope.Id, new UpdateDeviceMetadataRequest("Renamed", null)))
            .FriendlyName.Should().Be("Renamed");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_renames_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceMetadataAsync_renames_device));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xCCCC0005",
            "Original Name",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(
            userId, device.Id, new UpdateDeviceMetadataRequest("Renamed Device", null));

        result.FriendlyName.Should().Be("Renamed Device");
        result.DeviceId.Should().Be(device.Id);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_updates_capability_friendly_names()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceMetadataAsync_updates_capability_friendly_names));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xCCCC0006",
            "Multi Switch",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "state_l1", "State", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "state_l2", "State", true, null));
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(
            userId,
            device.Id,
            new UpdateDeviceMetadataRequest(
                "Multi Switch",
                new Dictionary<string, string?>
                {
                    ["state_l1"] = "Left Light",
                    ["state_l2"] = "Right Light"
                }));

        result.CapabilityFriendlyNames.Should().ContainKey("state_l1").WhoseValue.Should().Be("Left Light");
        result.CapabilityFriendlyNames.Should().ContainKey("state_l2").WhoseValue.Should().Be("Right Light");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_throws_not_found_when_device_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceMetadataAsync_throws_not_found_when_device_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var userId = Guid.NewGuid();

        var action = async () => await service.UpdateDeviceMetadataAsync(
            userId, Guid.NewGuid(), new UpdateDeviceMetadataRequest("Name", null));

        await action.Should().ThrowAsync<Reeve.Application.Devices.DeviceNotFoundException>();
    }

    private static LogicalDevice AddGangDevice(ReeveDbContext dbContext, TestClock clock, string externalId = "0xDDDD0001")
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), externalId, "Gang Device", "Switch", null, DeviceAvailability.Online, clock.UtcNow);
        return device;
    }

    private static async Task<(int gangRows, string? deviceName, string? l1Friendly)> ReadBackAsync(string dbName, Guid deviceId)
    {
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var rows = await Task.FromResult(fresh.DeviceChannelLabels.Count(l => l.LogicalDeviceId == deviceId));
        var device = fresh.LogicalDevices.Single(d => d.Id == deviceId);
        var l1 = fresh.DeviceCapabilities.Where(c => c.LogicalDeviceId == deviceId && c.CapabilityKey == "state_l1")
            .Select(c => c.FriendlyName).FirstOrDefault();
        return (rows, device.FriendlyName, l1);
    }

    [Theory]
    [InlineData("outlet.channels[1].isOn", "outlet.channels", 1)]
    [InlineData("switch.channels[0].isOn", "switch.channels", 0)]
    [InlineData("scenecontroller.channels[3].isOn", "scenecontroller.channels", 3)]
    public async Task UpdateDeviceMetadataAsync_gang_key_stores_channel_label(string key, string expectedRoot, int expectedIndex)
    {
        var dbName = $"{nameof(UpdateDeviceMetadataAsync_gang_key_stores_channel_label)}_{expectedRoot}_{expectedIndex}";
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { [key] = "Kitchen Left" }));

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var row = fresh.DeviceChannelLabels.Single(l => l.LogicalDeviceId == device.Id);
        row.CapabilityKey.Should().Be(expectedRoot);
        row.ChannelIndex.Should().Be(expectedIndex);
        row.FriendlyName.Should().Be("Kitchen Left");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_label_save_waits_for_the_revalidation_lock_a_renumber_rewrite_holds()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_label_save_waits_for_the_revalidation_lock_a_renumber_rewrite_holds);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();
        using var rewrite = TestDbContextFactory.Create(dbName, ensureFresh: false);
        await using var rewriteTransaction = await rewrite.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireAsync(rewrite, [device.Id], CancellationToken.None);

        var save = service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Kitchen Left" }));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(dbName, save);

        save.IsCompleted.Should().BeFalse("a rewrite moving this device's labels holds the lock first");
        await rewriteTransaction.CommitAsync();
        await save.WaitAsync(TimeSpan.FromSeconds(30));
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        fresh.DeviceChannelLabels.Single(l => l.LogicalDeviceId == device.Id).FriendlyName.Should().Be("Kitchen Left");
    }

    [Theory]
    [InlineData("outlet.channels[1].isOff")]
    [InlineData(" outlet.channels[1].isOn")]
    [InlineData("outlet.channels[01].isOn")]
    [InlineData("outlet.channels[1].isOn\n")]
    [InlineData("outlet.channels[99999999999999999999].isOn")]
    public async Task UpdateDeviceMetadataAsync_near_miss_key_writes_nothing(string key)
    {
        var dbName = $"{nameof(UpdateDeviceMetadataAsync_near_miss_key_writes_nothing)}_{Math.Abs(key.GetHashCode())}";
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { [key] = "Nope" }));

        result.CapabilityFriendlyNames.Should().BeEmpty();
        var (rows, _, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_overlong_root_falls_through()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_overlong_root_falls_through);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var key = new string('A', 300) + ".channels[1].isOn";
        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { [key] = "Nope" }));

        result.CapabilityFriendlyNames.Should().BeEmpty();
        var (rows, _, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_real_capability_key_still_renames_the_capability()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_real_capability_key_still_renames_the_capability);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "state_l1", "State", true, null));
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["state_l1"] = "Porch" }));

        result.CapabilityFriendlyNames.Should().ContainKey("state_l1").WhoseValue.Should().Be("Porch");
        var (rows, _, l1) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
        l1.Should().Be("Porch");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_gang_key_upserts_single_row()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_gang_key_upserts_single_row);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[2].isOn"] = "First" }));
        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[2].isOn"] = "Second" }));

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var row = fresh.DeviceChannelLabels.Single(l => l.LogicalDeviceId == device.Id);
        row.FriendlyName.Should().Be("Second");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UpdateDeviceMetadataAsync_blank_gang_value_deletes_row(string? blank)
    {
        var dbName = $"{nameof(UpdateDeviceMetadataAsync_blank_gang_value_deletes_row)}_{blank?.Length ?? -1}";
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Existing" }));
        var (before, _, _) = await ReadBackAsync(dbName, device.Id);
        before.Should().Be(1);

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = blank }));

        var (after, _, _) = await ReadBackAsync(dbName, device.Id);
        after.Should().Be(0);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_blank_gang_value_on_absent_row_is_noop()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_blank_gang_value_on_absent_row_is_noop);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[5].isOn"] = "" }));

        result.CapabilityFriendlyNames.Should().BeEmpty();
        var (rows, _, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_tab_gang_value_is_rejected_not_deleted()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_tab_gang_value_is_rejected_not_deleted);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Existing" }));

        var action = async () => await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "\t" }));

        await action.Should().ThrowAsync<ArgumentException>();
        var (rows, _, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(1);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_overlong_gang_value_is_rejected()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_overlong_gang_value_is_rejected);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var action = async () => await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = new string('x', 201) }));

        await action.Should().ThrowAsync<ArgumentException>();
        var (rows, _, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
    }

    [Theory]
    [InlineData("By the door\u00AD")]
    [InlineData("\u0600bad")]
    [InlineData("\u200B")]
    [InlineData("\u3164")]
    public async Task UpdateDeviceMetadataAsync_invisible_gang_value_stores(string name)
    {
        var dbName = $"{nameof(UpdateDeviceMetadataAsync_invisible_gang_value_stores)}_{Math.Abs(name.GetHashCode())}";
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = name }));

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        fresh.DeviceChannelLabels.Count(l => l.LogicalDeviceId == device.Id).Should().Be(1);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_rejects_whole_request_when_later_gang_value_invalid()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_rejects_whole_request_when_later_gang_value_invalid);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "state_l1", "State", true, null));
        await dbContext.SaveChangesAsync();

        var payload = new Dictionary<string, string?>
        {
            ["outlet.channels[1].isOn"] = "Valid Gang",
            ["state_l1"] = "Changed Cap",
            ["outlet.channels[2].isOn"] = new string('x', 201)
        };

        var action = async () => await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("New Device Name", payload));

        await action.Should().ThrowAsync<ArgumentException>();

        var (rows, deviceName, l1) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
        l1.Should().BeNull();
        deviceName.Should().Be("Gang Device");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_high_index_gang_key_stored()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_high_index_gang_key_stored);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[7].isOn"] = "Way Out There" }));

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var row = fresh.DeviceChannelLabels.Single(l => l.LogicalDeviceId == device.Id);
        row.ChannelIndex.Should().Be(7);
        row.FriendlyName.Should().Be("Way Out There");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_echoes_gang_override()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_echoes_gang_override);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Kitchen Left" }));

        result.CapabilityFriendlyNames.Should().ContainKey("outlet.channels[1].isOn")
            .WhoseValue.Should().Be("Kitchen Left");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_echo_drops_deleted_gang_key()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_echo_drops_deleted_gang_key);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddGangDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Kitchen Left" }));
        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Gang Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = null }));

        result.CapabilityFriendlyNames.Should().NotContainKey("outlet.channels[1].isOn");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_concurrent_gang_insert_throws_DuplicateResourceException()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_concurrent_gang_insert_throws_DuplicateResourceException);
        using var seedContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var device = AddGangDevice(seedContext, clock);
        await seedContext.SaveChangesAsync();

        var connectionString = seedContext.Database.GetConnectionString()!;
        var interceptor = new ConcurrentGangInsertInterceptor(connectionString, device.Id, "outlet.channels", 1, "Concurrent");
        var interceptedOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptor)
            .Options;
        using var interceptedContext = new ReeveDbContext(interceptedOptions);
        var service = CreateService(interceptedContext, clock);

        var act = () => service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Renamed Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Mine" }));

        await act.Should().ThrowAsync<DuplicateResourceException>();
        interceptor.Fired.Should().BeTrue("the interceptor must have injected the concurrent colliding row");

        var (rows, deviceName, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(1);
        deviceName.Should().Be("Gang Device");
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        fresh.DeviceChannelLabels.Single(l => l.LogicalDeviceId == device.Id).FriendlyName.Should().Be("Concurrent");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_concurrent_gang_delete_converges_and_persists_rename()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_concurrent_gang_delete_converges_and_persists_rename);
        using var seedContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var device = AddGangDevice(seedContext, clock);
        seedContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device.Id, "outlet.channels", 1, "Existing"));
        await seedContext.SaveChangesAsync();

        var connectionString = seedContext.Database.GetConnectionString()!;
        var interceptor = new ConcurrentGangDeleteInterceptor(connectionString, device.Id, "outlet.channels", 1);
        var interceptedOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptor)
            .Options;
        using var interceptedContext = new ReeveDbContext(interceptedOptions);
        var service = CreateService(interceptedContext, clock);

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Renamed Device", new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = null }));

        interceptor.Fired.Should().BeTrue("the interceptor must have removed the row concurrently");

        var (rows, deviceName, _) = await ReadBackAsync(dbName, device.Id);
        rows.Should().Be(0);
        deviceName.Should().Be("Renamed Device");
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        fresh.AuditEntries.Count(a => a.EventType == "devices.metadata.updated").Should().Be(1);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_loses_both_races_throws_DuplicateResourceException_not_500()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_loses_both_races_throws_DuplicateResourceException_not_500);
        using var seedContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var device = AddGangDevice(seedContext, clock);
        seedContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device.Id, "outlet.channels", 1, "Existing"));
        await seedContext.SaveChangesAsync();

        var connectionString = seedContext.Database.GetConnectionString()!;
        var interceptor = new LoseBothRacesInterceptor(connectionString, device.Id);
        var interceptedOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptor)
            .Options;
        using var interceptedContext = new ReeveDbContext(interceptedOptions);
        var service = CreateService(interceptedContext, clock);

        var act = () => service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Renamed Device", new Dictionary<string, string?>
            {
                ["outlet.channels[1].isOn"] = null,
                ["outlet.channels[2].isOn"] = "New Two",
            }));

        await act.Should().ThrowAsync<DuplicateResourceException>();
        interceptor.Calls.Should().BeGreaterThanOrEqualTo(2, "both saves — the initial one and the tolerant re-save — must have run");
    }

    private const string CriticalToggleKey = "outlet.isOn";
    private const string CriticalMeterKey = "outlet.power";

    private static LogicalDevice AddDescriptorDevice(
        ReeveDbContext dbContext,
        TestClock clock,
        string externalId = "0xEEEE0001")
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), externalId, "Critical Device", "Outlet", null, DeviceAvailability.Online, clock.UtcNow);

        var descriptor = new CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Outlet,
            [
                new CapabilityAvailability(CriticalToggleKey, CapabilityKind.Toggle, true, "Power"),
                new CapabilityAvailability(CriticalMeterKey, CapabilityKind.Number, false, "Power draw"),
            ]);

        var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceId,
            JsonDocument.Parse("""{"state":"ON"}"""),
            clock.UtcNow,
            clock.UtcNow,
            typedStateJson: null,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));

        return device;
    }

    private static LogicalDevice AddSensorReportedSecondsAgo(
        ReeveDbContext dbContext,
        TestClock clock,
        int reportedSecondsAgo,
        string externalId = "0xEEEE0002")
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), externalId, "Soil Probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow);

        var descriptor = new CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Sensor,
            [new CapabilityAvailability(SensorReadingKey, CapabilityKind.Number, false, "Soil moisture", Unit: "percent")]);

        var reportedAt = clock.UtcNow.AddSeconds(-reportedSecondsAgo);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.Sources.First(s => s.Id == device.ActiveSourceId).Id,
            JsonDocument.Parse("{\"soil_moisture\":42}"),
            reportedAt,
            reportedAt,
            typedStateJson: null,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));

        return device;
    }

    private const string SensorReadingKey = "sensor.soilMoisture";

    private static (IDeviceRealtimeNotifier Notifier, List<DeviceStateChangedEvent> Pushed) CreateCapturingNotifier()
    {
        var pushed = new List<DeviceStateChangedEvent>();
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier
            .NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return (notifier, pushed);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_flagging_capability_critical_pushes_overlaid_descriptor()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_flagging_capability_critical_pushes_overlaid_descriptor);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddDescriptorDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Critical Device", null, new Dictionary<string, bool> { [CriticalToggleKey] = true }));

        pushed.Should().ContainSingle();
        var pushedEvent = pushed[0];
        pushedEvent.DeviceId.Should().Be(device.Id);
        pushedEvent.DeviceType.Should().Be("Outlet");
        pushedEvent.AvailabilityDescriptor.Should().NotBeNull();
        pushedEvent.AvailabilityDescriptor!.Capabilities.Single(c => c.Key == CriticalToggleKey).IsCritical
            .Should().BeTrue("the flagged capability must arrive at SystemUI already overlaid");
        pushedEvent.AvailabilityDescriptor.Capabilities.Single(c => c.Key == CriticalMeterKey).IsCritical
            .Should().BeFalse("only the flagged key flips");
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_clearing_critical_flag_pushes_descriptor_with_flag_false()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_clearing_critical_flag_pushes_descriptor_with_flag_false);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddDescriptorDevice(dbContext, clock);
        device.SetCriticalCapabilityKeys([CriticalToggleKey]);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Critical Device", null, new Dictionary<string, bool> { [CriticalToggleKey] = false }));

        pushed.Should().ContainSingle();
        pushed[0].AvailabilityDescriptor.Should().NotBeNull();
        pushed[0].AvailabilityDescriptor!.Capabilities.Single(c => c.Key == CriticalToggleKey).IsCritical
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateDeviceMetadataAsync_unchanged_critical_set_pushes_nothing(bool seedFlagged)
    {
        var dbName = $"{nameof(UpdateDeviceMetadataAsync_unchanged_critical_set_pushes_nothing)}_{seedFlagged}";
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddDescriptorDevice(dbContext, clock);
        if (seedFlagged)
        {
            device.SetCriticalCapabilityKeys([CriticalToggleKey]);
        }

        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Critical Device", null, new Dictionary<string, bool> { [CriticalToggleKey] = seedFlagged }));

        pushed.Should().BeEmpty();
        notifier.ReceivedCalls().Should().BeEmpty("an idempotent write must push nothing at all");
        result.CriticalCapabilities.Should().BeEquivalentTo(seedFlagged ? [CriticalToggleKey] : Array.Empty<string>());
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_without_critical_map_pushes_nothing()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_without_critical_map_pushes_nothing);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddDescriptorDevice(dbContext, clock);
        device.SetCriticalCapabilityKeys([CriticalToggleKey]);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Renamed Only"));

        pushed.Should().BeEmpty();
        notifier.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_notifier_failure_does_not_fail_the_write()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_notifier_failure_does_not_fail_the_write);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier
            .NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("SignalR hub is down"));
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddDescriptorDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Renamed Device", null, new Dictionary<string, bool> { [CriticalToggleKey] = true }));

        result.CriticalCapabilities.Should().BeEquivalentTo([CriticalToggleKey]);
        result.FriendlyName.Should().Be("Renamed Device");
        await notifier.Received(1).NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>());

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var persisted = fresh.LogicalDevices.Single(d => d.Id == device.Id);
        persisted.FriendlyName.Should().Be("Renamed Device");
        persisted.CriticalCapabilityKeysJson.Should().Contain(CriticalToggleKey);
    }

    [Fact]
    public async Task UpdateDeviceMetadataAsync_without_notifier_still_writes_critical_keys()
    {
        var dbName = nameof(UpdateDeviceMetadataAsync_without_notifier_still_writes_critical_keys);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, clock);
        var device = AddDescriptorDevice(dbContext, clock);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Critical Device", null, new Dictionary<string, bool> { [CriticalToggleKey] = true }));

        result.CriticalCapabilities.Should().BeEquivalentTo([CriticalToggleKey]);

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        fresh.LogicalDevices.Single(d => d.Id == device.Id).CriticalCapabilityKeysJson
            .Should().Contain(CriticalToggleKey);
    }

    private sealed class ConcurrentGangInsertInterceptor : SaveChangesInterceptor
    {
        private readonly string _connectionString;
        private readonly Guid _deviceId;
        private readonly string _root;
        private readonly int _index;
        private readonly string _name;

        public ConcurrentGangInsertInterceptor(string connectionString, Guid deviceId, string root, int index, string name)
        {
            _connectionString = connectionString;
            _deviceId = deviceId;
            _root = root;
            _index = index;
            _name = name;
        }

        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await using var side = new ReeveDbContext(
                    new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(_connectionString).Options);
                side.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), _deviceId, _root, _index, _name));
                await side.SaveChangesAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ConcurrentGangDeleteInterceptor : SaveChangesInterceptor
    {
        private readonly string _connectionString;
        private readonly Guid _deviceId;
        private readonly string _root;
        private readonly int _index;

        public ConcurrentGangDeleteInterceptor(string connectionString, Guid deviceId, string root, int index)
        {
            _connectionString = connectionString;
            _deviceId = deviceId;
            _root = root;
            _index = index;
        }

        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await using var side = new ReeveDbContext(
                    new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(_connectionString).Options);
                var row = await side.DeviceChannelLabels.SingleAsync(
                    l => l.LogicalDeviceId == _deviceId && l.CapabilityKey == _root && l.ChannelIndex == _index, cancellationToken);
                side.DeviceChannelLabels.Remove(row);
                await side.SaveChangesAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class LoseBothRacesInterceptor : SaveChangesInterceptor
    {
        private readonly string _connectionString;
        private readonly Guid _deviceId;
        private int _calls;

        public LoseBothRacesInterceptor(string connectionString, Guid deviceId)
        {
            _connectionString = connectionString;
            _deviceId = deviceId;
        }

        public int Calls => _calls;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await using var side = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(_connectionString).Options);

            if (_calls == 0)
            {
                var row = await side.DeviceChannelLabels.SingleAsync(
                    l => l.LogicalDeviceId == _deviceId && l.CapabilityKey == "outlet.channels" && l.ChannelIndex == 1, cancellationToken);
                side.DeviceChannelLabels.Remove(row);
                await side.SaveChangesAsync(cancellationToken);
            }
            else if (_calls == 1)
            {
                side.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), _deviceId, "outlet.channels", 2, "Concurrent"));
                await side.SaveChangesAsync(cancellationToken);
            }

            _calls++;
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task A_realtime_push_labels_a_sensor_by_the_configured_window_not_a_built_in_one()
    {
        var dbName = nameof(A_realtime_push_labels_a_sensor_by_the_configured_window_not_a_built_in_one);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(
            dbContext, clock, notifier, freshness: new AutomationFreshnessOptions { SensorLabelTtlSeconds = 60 });
        var device = AddSensorReportedSecondsAgo(dbContext, clock, reportedSecondsAgo: 300);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe", null, new Dictionary<string, bool> { [SensorReadingKey] = true }));

        pushed.Should().ContainSingle();
        pushed[0].Freshness.Should().Be("stale");
    }

    [Fact]
    public async Task A_realtime_push_calls_a_sensor_fresh_when_the_configured_window_covers_its_age()
    {
        var dbName = nameof(A_realtime_push_calls_a_sensor_fresh_when_the_configured_window_covers_its_age);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(
            dbContext, clock, notifier, freshness: new AutomationFreshnessOptions { SensorLabelTtlSeconds = 1200 });
        var device = AddSensorReportedSecondsAgo(dbContext, clock, reportedSecondsAgo: 600);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe", null, new Dictionary<string, bool> { [SensorReadingKey] = true }));

        pushed.Should().ContainSingle();
        pushed[0].Freshness.Should().Be("fresh");
    }

    [Fact]
    public async Task Saving_a_per_device_freshness_window_stores_it_and_echoes_it_back()
    {
        var dbName = nameof(Saving_a_per_device_freshness_window_stores_it_and_echoes_it_back);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, _) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddSensorReportedSecondsAgo(dbContext, clock, reportedSecondsAgo: 60);
        await dbContext.SaveChangesAsync();

        var response = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe") { FreshnessTtlSecondsOverride = 2400 });

        response.FreshnessTtlSecondsOverride.Should().Be(2400);
        dbContext.LogicalDevices.Single(d => d.Id == device.Id)
            .FreshnessTtlSecondsOverride.Should().Be(2400);
    }

    [Fact]
    public async Task A_saved_window_then_decides_the_pushed_freshness_label()
    {
        var dbName = nameof(A_saved_window_then_decides_the_pushed_freshness_label);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, pushed) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddSensorReportedSecondsAgo(dbContext, clock, reportedSecondsAgo: 300);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe", null, new Dictionary<string, bool> { [SensorReadingKey] = true })
            {
                FreshnessTtlSecondsOverride = 60,
            });

        pushed.Should().ContainSingle();
        pushed[0].Freshness.Should().Be("stale", "300 s is outside the 60 s the operator chose for THIS device");
    }

    [Fact]
    public async Task Omitting_the_window_leaves_an_existing_one_untouched()
    {
        var dbName = nameof(Omitting_the_window_leaves_an_existing_one_untouched);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, _) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddSensorReportedSecondsAgo(dbContext, clock, reportedSecondsAgo: 60);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe") { FreshnessTtlSecondsOverride = 2400 });
        var response = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Renamed Probe"));

        response.FreshnessTtlSecondsOverride.Should().Be(2400);
    }

    [Fact]
    public async Task Sending_zero_clears_the_window_and_returns_the_device_to_its_default()
    {
        var dbName = nameof(Sending_zero_clears_the_window_and_returns_the_device_to_its_default);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var (notifier, _) = CreateCapturingNotifier();
        var service = CreateServiceWithNotifier(dbContext, clock, notifier);
        var device = AddSensorReportedSecondsAgo(dbContext, clock, reportedSecondsAgo: 60);
        await dbContext.SaveChangesAsync();

        await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe") { FreshnessTtlSecondsOverride = 2400 });
        var response = await service.UpdateDeviceMetadataAsync(Guid.NewGuid(), device.Id,
            new UpdateDeviceMetadataRequest("Soil Probe") { FreshnessTtlSecondsOverride = 0 });

        response.FreshnessTtlSecondsOverride.Should().BeNull();
    }
}
