using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Household;
using Reeve.Domain.Permissions;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Devices;
using Reeve.Infrastructure.Utility;
using AwesomeAssertions;
using NSubstitute;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityMeterServiceTests : IDisposable
{
    private readonly ReeveDbContext _dbContext;
    private readonly TestClock _clock;
    private readonly UtilityMeterService _service;
    private readonly IDeviceModelRevalidator _revalidator = Substitute.For<IDeviceModelRevalidator>();
    private readonly IMeterSourceWriteGuard _sourceGuard = PassingGuard();
    private readonly IDeviceService _deviceService = Substitute.For<IDeviceService>();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _sourceDeviceId = Guid.NewGuid();
    private readonly Guid _roomId = Guid.NewGuid();

    public UtilityMeterServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _dbContext = new ReeveDbContext(options);
        SeedViewAccess();
        _clock = new TestClock(DateTimeOffset.UtcNow);
        _deviceService.GetTypedDevicesBulkAsync(default, default!, default)
            .ReturnsForAnyArgs(Array.Empty<TypedDeviceDetailResponse>());
        _service = new UtilityMeterService(_dbContext, _clock, TestAccessContexts.Create(_dbContext, Substitute.For<IAuthorizationService>()), _revalidator, _sourceGuard, _deviceService);

        var source = new DeviceSource(Guid.NewGuid(), $"ext-{_sourceDeviceId:N}", "Sensor", "1.0", _clock.UtcNow);
        _dbContext.LogicalDevices.Add(new LogicalDevice(_sourceDeviceId, "Sensor", "Meter Source", roomId: null, source, _clock.UtcNow));
        _dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    private void SeedViewAccess()
    {
        var permissionId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _dbContext.Permissions.Add(new Permission(permissionId, PermissionCodes.DevicesView, "Devices view", "View devices", true));
        _dbContext.Roles.Add(new Role(roleId, "Viewer", "Viewer role", false));
        _dbContext.RolePermissions.Add(new RolePermission(roleId, permissionId));
        _dbContext.Users.Add(new User(_userId, $"u{_userId:N}", "User", null, UserStatus.Active, false));
        _dbContext.UserRoles.Add(new UserRole(_userId, roleId, DateTimeOffset.UnixEpoch));
        _dbContext.SaveChanges();
    }

    [Fact]
    public async Task CreateMeterAsync_ValidRequest_CreatesMeter()
    {
        var request = new CreateUtilityMeterRequest(
            "Main Electricity",
            "Electricity",
            _sourceDeviceId,
            "energy_import",
            "kWh",
            "CumulativeCounter",
            null,
            null,
            true,
            "Main house meter");

        var result = await _service.CreateMeterAsync(_userId, request);

        result.Name.Should().Be("Main Electricity");
        result.Description.Should().Be("Main house meter");
        result.UtilityType.Should().Be("Electricity");

        var meter = await _dbContext.UtilityMeters.FirstOrDefaultAsync(m => m.Id == result.Id);
        meter.Should().NotBeNull();
        meter!.Name.Should().Be("Main Electricity");
    }

    private CreateUtilityMeterRequest NewMeter(Guid? parentMeterId = null, bool included = true, string type = "Electricity", bool? marked = true) =>
        new("Mains", type, _sourceDeviceId, "energy_import", "kWh", "CumulativeCounter", null, parentMeterId, included, null, marked);

    private static UpdateUtilityMeterRequest Changed(UtilityMeterResponse meter, bool? marked = null) =>
        new(meter.Name, meter.UtilityType, meter.SourceDeviceId, meter.SourceProperty, meter.Unit, meter.MeasurementKind,
            meter.LocationId, meter.ParentMeterId, meter.IncludeInCalculations, meter.Description, marked);

    [Fact]
    public async Task A_meter_is_unmarked_unless_the_request_marks_it_and_an_update_without_the_mark_leaves_it()
    {
        var unmarked = await _service.CreateMeterAsync(_userId, NewMeter(marked: null));
        unmarked.MeasuresWholeSupply.Should().BeFalse();

        var marked = await _service.UpdateMeterAsync(_userId, unmarked.Id, Changed(unmarked, marked: true));
        var renamed = await _service.UpdateMeterAsync(_userId, marked.Id, Changed(marked) with { Name = "House" });
        var cleared = await _service.UpdateMeterAsync(_userId, renamed.Id, Changed(renamed, marked: false));

        marked.MeasuresWholeSupply.Should().BeTrue();
        renamed.MeasuresWholeSupply.Should().BeTrue();
        cleared.MeasuresWholeSupply.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true, "Electricity", "A meter behind another meter cannot measure the whole supply.*")]
    [InlineData(false, false, "Electricity", "A meter left out of calculations cannot measure the whole supply.*")]
    [InlineData(false, true, "Gas", "Only an electricity meter can measure the whole supply.")]
    public async Task A_meter_that_cannot_measure_the_whole_supply_is_refused_on_create_and_on_change(
        bool behindAnother, bool included, string type, string refusal)
    {
        Guid? parent = behindAnother ? AddMeter(Guid.NewGuid(), null).Id : null;

        var create = () => _service.CreateMeterAsync(_userId, NewMeter(parent, included, type));

        await create.Should().ThrowAsync<ArgumentException>().WithMessage(refusal);

        var meter = await _service.CreateMeterAsync(_userId, NewMeter());
        var change = () => _service.UpdateMeterAsync(_userId, meter.Id,
            Changed(meter) with { ParentMeterId = parent, IncludeInCalculations = included, UtilityType = type });

        await change.Should().ThrowAsync<ArgumentException>().WithMessage(refusal);
    }

    [Fact]
    public async Task A_second_marked_meter_on_the_same_device_is_refused_by_the_name_of_the_first()
    {
        var first = await _service.CreateMeterAsync(_userId, NewMeter());
        var second = await _service.CreateMeterAsync(_userId, NewMeter(marked: false) with { Name = "Power" });

        var mark = () => _service.UpdateMeterAsync(_userId, second.Id, Changed(second, marked: true));
        var keep = () => _service.UpdateMeterAsync(_userId, first.Id, Changed(first));

        await mark.Should().ThrowAsync<ArgumentException>()
            .WithMessage("\"Mains\" already measures the whole supply on this device. Clear it there first.");
        await keep.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("999")]
    [InlineData("Plasma")]
    public async Task CreateMeterAsync_InvalidUtilityType_Throws_AndPersistsNothing(string badUtilityType)
    {
        var request = new CreateUtilityMeterRequest(
            "Bad Meter",
            badUtilityType,
            _sourceDeviceId,
            "energy_import",
            "kWh",
            "CumulativeCounter",
            null,
            null,
            true,
            null);

        var act = () => _service.CreateMeterAsync(_userId, request);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*not a valid UtilityType*");
        (await _dbContext.UtilityMeters.AnyAsync()).Should().BeFalse(
            "an invalid enum must not create a meter row");
    }

    [Fact]
    public async Task GetMetersAsync_ReturnsAllMeters()
    {
        var meter1 = new UtilityMeter(Guid.NewGuid(), "Meter 1", Domain.Entities.UtilityType.Electricity, _sourceDeviceId, "p1", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, "Desc 1", _clock.UtcNow);
        var meter2 = new UtilityMeter(Guid.NewGuid(), "Meter 2", Domain.Entities.UtilityType.Gas, Guid.NewGuid(), "p2", "m3", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, "Desc 2", _clock.UtcNow);
        _dbContext.UtilityMeters.AddRange(meter1, meter2);
        await _dbContext.SaveChangesAsync();

        var result = await _service.GetMetersAsync(_userId);

        result.Should().HaveCount(2);
        result.Should().Contain(m => m.Name == "Meter 1");
        result.Should().Contain(m => m.Name == "Meter 2");
    }

    [Fact]
    public async Task UpdateMeterAsync_ExistingMeter_UpdatesFields()
    {
        var meter = new UtilityMeter(Guid.NewGuid(), "Old Name", Domain.Entities.UtilityType.Electricity, _sourceDeviceId, "p1", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, "Old Desc", _clock.UtcNow);
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var request = new UpdateUtilityMeterRequest(
            "New Name",
            "Electricity",
            meter.SourceDeviceId,
            meter.SourceProperty,
            "Wh",
            "DeltaUsage",
            null,
            null,
            false,
            "New Desc");

        var result = await _service.UpdateMeterAsync(_userId, meter.Id, request);

        result.Name.Should().Be("New Name");
        result.Unit.Should().Be("Wh");
        result.MeasurementKind.Should().Be("DeltaUsage");
        result.IncludeInCalculations.Should().BeFalse();
        result.Description.Should().Be("New Desc");
    }

    [Fact]
    public async Task Creating_a_meter_saves_it_under_the_source_guard_and_a_refusal_saves_nothing()
    {
        _sourceGuard.WriteAsync(_sourceDeviceId, Arg.Any<Func<Task>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UtilityMeterSourceBeingDeletedException(_sourceDeviceId, ["Acme"])));

        var act = () => _service.CreateMeterAsync(_userId, CreateRequest());

        await act.Should().ThrowAsync<UtilityMeterSourceBeingDeletedException>();
        _dbContext.ChangeTracker.Clear();
        (await _dbContext.UtilityMeters.AnyAsync()).Should().BeFalse();
        await _revalidator.DidNotReceiveWithAnyArgs().RevalidateObjectAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task Pointing_a_meter_at_another_device_saves_under_the_source_guard_of_the_new_device()
    {
        var otherDeviceId = Guid.NewGuid();
        _dbContext.LogicalDevices.Add(new LogicalDevice(otherDeviceId, "Sensor", "Other Source", roomId: null,
            new DeviceSource(Guid.NewGuid(), $"ext-{otherDeviceId:N}", "Sensor", "1.0", _clock.UtcNow), _clock.UtcNow));
        var meter = new UtilityMeter(Guid.NewGuid(), "Main", Domain.Entities.UtilityType.Electricity, _sourceDeviceId, "energy_import", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, _clock.UtcNow);
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        await _service.UpdateMeterAsync(_userId, meter.Id, UpdateRequest(_sourceDeviceId));
        await _sourceGuard.DidNotReceiveWithAnyArgs().WriteAsync(default, default!, default);

        await _service.UpdateMeterAsync(_userId, meter.Id, UpdateRequest(otherDeviceId));
        await _sourceGuard.Received(1).WriteAsync(otherDeviceId, Arg.Any<Func<Task>>(), Arg.Any<CancellationToken>());
        _dbContext.ChangeTracker.Clear();
        (await _dbContext.UtilityMeters.SingleAsync()).SourceDeviceId.Should().Be(otherDeviceId);
    }

    [Fact]
    public async Task DeleteMeterAsync_ExistingMeter_RemovesFromDb()
    {
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, _sourceDeviceId, "p1", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, _clock.UtcNow);
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        await _service.DeleteMeterAsync(_userId, meter.Id);

        var exists = await _dbContext.UtilityMeters.AnyAsync(m => m.Id == meter.Id);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task Saving_a_meter_runs_its_object_scan_and_the_update_carries_the_device_it_pointed_at_before()
    {
        const string type = UtilityMeterReferenceSource.ReferenceObjectType;
        var created = await _service.CreateMeterAsync(_userId, CreateRequest());
        await _revalidator.Received(1).RevalidateObjectAsync(type, created.Id, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 0), Arg.Any<CancellationToken>());
        var before = new[] { Guid.NewGuid() };
        _revalidator.ReadReferencedDeviceIdsAsync(type, created.Id, Arg.Any<CancellationToken>()).Returns(before);

        await _service.UpdateMeterAsync(_userId, created.Id, UpdateRequest(_sourceDeviceId));

        await _revalidator.Received(1).RevalidateObjectAsync(type, created.Id, before, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deleting_a_meter_runs_its_object_scan_after_the_row_is_gone()
    {
        const string type = UtilityMeterReferenceSource.ReferenceObjectType;
        var created = await _service.CreateMeterAsync(_userId, CreateRequest());
        var before = new[] { _sourceDeviceId };
        _revalidator.ReadReferencedDeviceIdsAsync(type, created.Id, Arg.Any<CancellationToken>()).Returns(before);
        var meterStillStored = true;
        _revalidator.When(r => r.RevalidateObjectAsync(type, created.Id, before, Arg.Any<CancellationToken>()))
            .Do(_ => meterStillStored = _dbContext.UtilityMeters.Any(m => m.Id == created.Id));

        await _service.DeleteMeterAsync(_userId, created.Id);

        await _revalidator.Received(1).RevalidateObjectAsync(type, created.Id, before, Arg.Any<CancellationToken>());
        meterStillStored.Should().BeFalse();
    }

    [Fact]
    public async Task A_rejected_save_runs_no_scan()
    {
        var act = () => _service.CreateMeterAsync(_userId, CreateRequest(locationId: Guid.NewGuid()));

        await act.Should().ThrowAsync<RoomNotFoundException>();
        await _revalidator.DidNotReceiveWithAnyArgs().RevalidateObjectAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task CreateMeterAsync_NonexistentLocation_ThrowsRoomNotFound()
    {
        var request = CreateRequest(locationId: Guid.NewGuid());

        var act = () => _service.CreateMeterAsync(_userId, request);

        await act.Should().ThrowAsync<RoomNotFoundException>();
        (await _dbContext.UtilityMeters.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task CreateMeterAsync_NonexistentParentMeter_ThrowsUtilityMeterNotFound()
    {
        var request = CreateRequest(parentMeterId: Guid.NewGuid());

        var act = () => _service.CreateMeterAsync(_userId, request);

        await act.Should().ThrowAsync<UtilityMeterNotFoundException>();
        (await _dbContext.UtilityMeters.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task CreateMeterAsync_ExistingLocationAndParent_Succeeds()
    {
        var room = new Room(Guid.NewGuid(), Guid.NewGuid(), "Garage", 0, null, _clock.UtcNow);
        var parent = new UtilityMeter(Guid.NewGuid(), "Parent", Domain.Entities.UtilityType.Electricity, Guid.NewGuid(), "p", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, _clock.UtcNow);
        _dbContext.Rooms.Add(room);
        _dbContext.UtilityMeters.Add(parent);
        await _dbContext.SaveChangesAsync();

        var request = CreateRequest(locationId: room.Id, parentMeterId: parent.Id);

        var result = await _service.CreateMeterAsync(_userId, request);

        result.LocationId.Should().Be(room.Id);
        result.LocationName.Should().Be("Garage");
        result.ParentMeterId.Should().Be(parent.Id);
    }

    [Fact]
    public async Task UpdateMeterAsync_NonexistentLocation_ThrowsRoomNotFound()
    {
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, _sourceDeviceId, "p1", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, _clock.UtcNow);
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var request = UpdateRequest(meter.SourceDeviceId, locationId: Guid.NewGuid());

        var act = () => _service.UpdateMeterAsync(_userId, meter.Id, request);

        await act.Should().ThrowAsync<RoomNotFoundException>();
    }

    [Fact]
    public async Task UpdateMeterAsync_NonexistentParentMeter_ThrowsUtilityMeterNotFound()
    {
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, _sourceDeviceId, "p1", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, _clock.UtcNow);
        _dbContext.UtilityMeters.Add(meter);
        await _dbContext.SaveChangesAsync();

        var request = UpdateRequest(meter.SourceDeviceId, parentMeterId: Guid.NewGuid());

        var act = () => _service.UpdateMeterAsync(_userId, meter.Id, request);

        await act.Should().ThrowAsync<UtilityMeterNotFoundException>();
    }

    [Theory]
    [InlineData("itself")]
    [InlineData("its sub-meter")]
    [InlineData("a meter behind its sub-meter")]
    public async Task A_meter_cannot_be_put_behind_itself_or_its_own_sub_meters(string newParent)
    {
        UtilityMeter Meter(string name, Guid? parent) => new(Guid.NewGuid(), name, Domain.Entities.UtilityType.Electricity, _sourceDeviceId, name,
            "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, parent, true, null, _clock.UtcNow);
        var main = Meter("main", null);
        var sub = Meter("sub", main.Id);
        var plug = Meter("plug", sub.Id);
        var other = Meter("other", null);
        _dbContext.UtilityMeters.AddRange(main, sub, plug, other);
        await _dbContext.SaveChangesAsync();
        var parent = newParent switch { "itself" => main.Id, "its sub-meter" => sub.Id, _ => plug.Id };

        var refused = () => _service.UpdateMeterAsync(_userId, main.Id, UpdateRequest(main.SourceDeviceId, parentMeterId: parent));

        await refused.Should().ThrowAsync<ArgumentException>();
        (await _dbContext.UtilityMeters.AsNoTracking().SingleAsync(m => m.Id == main.Id)).ParentMeterId.Should().BeNull();
        (await _service.UpdateMeterAsync(_userId, main.Id, UpdateRequest(main.SourceDeviceId, parentMeterId: other.Id)))
            .ParentMeterId.Should().Be(other.Id, "a parent outside its own sub-meters is accepted");
    }

    [Fact]
    public async Task GetAvailablePropertiesAsync_CarriesTheSourceDeviceRoom()
    {
        var (service, deviceId) = await ArrangePropertySourceAsync(("energy", "kWh"));

        var properties = await service.GetAvailablePropertiesAsync(_userId);

        var energy = properties.Should().ContainSingle(p => p.PropertyName == "energy").Subject;
        energy.DeviceId.Should().Be(deviceId);
        energy.RoomId.Should().Be(_roomId);
        energy.RoomName.Should().Be("Kitchen");
    }

    [Fact]
    public async Task GetAvailablePropertiesAsync_DeviceWithoutRoom_ReturnsNullRoom()
    {
        var (service, _) = await ArrangePropertySourceAsync(roomId: null, ("energy", "kWh"));

        var properties = await service.GetAvailablePropertiesAsync(_userId);

        var energy = properties.Should().ContainSingle(p => p.PropertyName == "energy").Subject;
        energy.RoomId.Should().BeNull();
        energy.RoomName.Should().BeNull();
    }

    [Fact]
    public async Task GetAvailablePropertiesAsync_ClassifiesEachPropertyForTheUtilityTypeFilter()
    {
        var (service, _) = await ArrangePropertySourceAsync(
            ("energy", "kWh"),
            ("power", "watt"),
            ("water_consumed", "m3"),
            ("battery", "percent"));

        var properties = await service.GetAvailablePropertiesAsync(_userId);

        properties.Single(p => p.PropertyName == "energy").MatchingUtilityTypes.Should().Contain("Electricity");
        properties.Single(p => p.PropertyName == "energy").SuggestedMeasurementKind.Should().Be("CumulativeCounter");
        properties.Single(p => p.PropertyName == "power").SuggestedMeasurementKind.Should().Be("InstantaneousPower");
        properties.Single(p => p.PropertyName == "water_consumed").MatchingUtilityTypes
            .Should().BeEquivalentTo("Water", "Gas", "Sewage");
        properties.Single(p => p.PropertyName == "battery").MatchingUtilityTypes.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAvailablePropertiesAsync_DoesNotOfferAPerChannelStateAsAMeterSource()
    {
        var (service, _) = await ArrangePropertySourceAsync(
            ("switch.channels[0].isOn", null),
            ("switch.channels[1].isOn", null),
            ("energy", "kWh"));

        var properties = await service.GetAvailablePropertiesAsync(_userId);

        properties.Should().ContainSingle().Which.PropertyName.Should().Be("energy");
    }

    [Fact]
    public async Task GetAvailablePropertiesAsync_StopsListingADeviceHiddenElsewhere_OnTheNextStateRead()
    {
        var (service, deviceId) = await ArrangePropertySourceAsync(("power", "W"));

        (await service.GetAvailablePropertiesAsync(_userId)).Should().Contain(p => p.DeviceId == deviceId);

        _dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
            _userId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        await _dbContext.SaveChangesAsync();

        (await service.GetAvailablePropertiesAsync(_userId)).Should().NotContain(p => p.DeviceId == deviceId);
    }


    private UtilityMeter AddMeter(Guid sourceDeviceId, Guid? parentMeterId, Domain.Entities.UtilityType type = Domain.Entities.UtilityType.Electricity, bool includeInCalculations = true, bool marked = false)
    {
        var meter = new UtilityMeter(Guid.NewGuid(), $"m-{sourceDeviceId:N}", type, sourceDeviceId, "energy", "kWh", Domain.Entities.MeasurementKind.CumulativeCounter, null, parentMeterId, includeInCalculations, null, _clock.UtcNow, marked);
        _dbContext.UtilityMeters.Add(meter);
        _dbContext.SaveChanges();
        return meter;
    }

    [Fact]
    public async Task The_main_meters_are_the_ones_marked_as_measuring_the_whole_supply()
    {
        var mainsDevice = Guid.NewGuid();
        var tvDevice = Guid.NewGuid();
        var coffeeDevice = Guid.NewGuid();
        var mains = AddMeter(mainsDevice, null, marked: true);
        AddMeter(tvDevice, mains.Id);
        AddMeter(coffeeDevice, mains.Id);
        AddMeter(Guid.NewGuid(), null);
        var excluded = AddMeter(Guid.NewGuid(), null, includeInCalculations: false);
        AddMeter(Guid.NewGuid(), excluded.Id);
        var gasMain = AddMeter(Guid.NewGuid(), null, Domain.Entities.UtilityType.Gas);
        AddMeter(Guid.NewGuid(), gasMain.Id, Domain.Entities.UtilityType.Gas);
        var waterUnderElectricity = AddMeter(Guid.NewGuid(), null);
        AddMeter(Guid.NewGuid(), waterUnderElectricity.Id, Domain.Entities.UtilityType.Water);

        var result = await _service.GetMainMeterDevicesAsync(_userId);

        var main = result.Mains.Should().ContainSingle().Subject;
        main.DeviceId.Should().Be(mainsDevice);
        main.SourceProperty.Should().Be("energy");
        main.SubMeterDeviceIds.Should().BeEquivalentTo([tvDevice, coffeeDevice]);
    }

    [Fact]
    public async Task A_main_meter_on_a_device_hidden_from_the_caller_is_not_named_and_neither_is_a_hidden_sub_meter()
    {
        var mainsDevice = Guid.NewGuid();
        var plugDevice = Guid.NewGuid();
        var mains = AddMeter(mainsDevice, null, marked: true);
        AddMeter(plugDevice, mains.Id);
        var before = await _service.GetMainMeterDevicesAsync(_userId);
        before.Mains.Should().ContainSingle(main => main.DeviceId == mainsDevice && main.SubMeterDeviceIds.Contains(plugDevice));

        _dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(_userId, plugDevice, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        await _dbContext.SaveChangesAsync();
        (await FreshService(_clock).GetMainMeterDevicesAsync(_userId)).Mains.Should().ContainSingle()
            .Which.SubMeterDeviceIds.Should().BeEmpty();

        _dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(_userId, mainsDevice, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        await _dbContext.SaveChangesAsync();

        (await FreshService(_clock).GetMainMeterDevicesAsync(_userId)).Mains.Should().BeEmpty();
    }

    [Fact]
    public async Task A_main_meter_is_named_only_inside_the_callers_access_window()
    {
        var wednesdayNoon = new TestClock(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        var mainsDevice = Guid.NewGuid();
        var mains = AddMeter(mainsDevice, null, marked: true);
        AddMeter(Guid.NewGuid(), mains.Id);
        _dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), _userId, mainsDevice, DayOfWeek.Wednesday, new TimeOnly(11, 0), new TimeOnly(13, 0)));
        await _dbContext.SaveChangesAsync();

        (await FreshService(wednesdayNoon).GetMainMeterDevicesAsync(_userId)).Mains.Should().ContainSingle(main => main.DeviceId == mainsDevice);

        wednesdayNoon.UtcNow = wednesdayNoon.UtcNow.AddHours(3);
        (await FreshService(wednesdayNoon).GetMainMeterDevicesAsync(_userId)).Mains.Should().BeEmpty();
    }

    [Fact]
    public async Task A_personal_access_token_learns_only_the_main_meters_within_its_device_scope()
    {
        var mainsDevice = Guid.NewGuid();
        var mains = AddMeter(mainsDevice, null, marked: true);
        AddMeter(Guid.NewGuid(), mains.Id);
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("pat"));
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns(principal);
        var authorization = Substitute.For<IAuthorizationService>();
        UtilityMeterService ScopedTo(params Guid[] scope)
        {
            authorization.FilterDevicesWithinPatScopeAsync(principal, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult<IReadOnlySet<Guid>>(call.Arg<IReadOnlyCollection<Guid>>().Where(scope.Contains).ToHashSet()));
            return new UtilityMeterService(_dbContext, _clock,
                TestAccessContexts.Create(_dbContext, authorization, accessor),
                _revalidator, _sourceGuard, _deviceService);
        }

        (await ScopedTo(mainsDevice).GetMainMeterDevicesAsync(_userId)).Mains.Should().ContainSingle(main => main.DeviceId == mainsDevice);
        (await ScopedTo().GetMainMeterDevicesAsync(_userId)).Mains.Should().BeEmpty();
    }

    private Guid AddElectricDevice(string name, string power, string energy)
    {
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{deviceId:N}", "Sensor", "1.0", _clock.UtcNow);
        _dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", name, roomId: null, source, _clock.UtcNow));
        _dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, power, "Power", false, "watt"));
        _dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, energy, "Energy", false, "watt_hour"));
        _dbContext.SaveChanges();
        return deviceId;
    }

    private static TypedDeviceDetailResponse Reporting(Guid deviceId, string availability, string power, double watts) =>
        new(deviceId, "ext", "Device", "Sensor", availability, null, null, null, null, null, null, null, "fresh", null, false, [],
            new EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null, false, true), [], [],
            CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                [power] = new(CapabilityKind.Number, Number: watts),
            });

    private (Guid House, Guid Kettle) AddHouseMeterWithAKettleBehind()
    {
        var house = AddElectricDevice("House meter", "sensor.power", "sensor.energy");
        var kettle = AddElectricDevice("Kettle", "outlet.power.power", "outlet.power.energy");
        var main = AddMeter(house, null, marked: true);
        AddMeter(kettle, main.Id);
        _deviceService.GetTypedDevicesBulkAsync(default, default!, default).ReturnsForAnyArgs(
        [
            Reporting(house, "Offline", "sensor.power", 900),
            Reporting(kettle, "Online", "outlet.power.power", 40),
        ]);
        return (house, kettle);
    }

    [Fact]
    public async Task The_draw_replaces_a_main_meter_that_is_offline_while_the_use_keeps_it()
    {
        var (house, kettle) = AddHouseMeterWithAKettleBehind();

        var result = await _service.GetMainMeterDevicesAsync(_userId);

        result.Draw!.Basis.Should().Be(HomeElectricityBasis.SubMeters);
        result.Draw.SilentMains.Should().Equal(new NamedDevice(house, "House meter"));
        result.Draw.Readings.Should().Equal(new CountedReading(kettle, "Kettle", "outlet.power.power"));
        result.Use!.Basis.Should().Be(HomeElectricityBasis.MainMeters);
        result.Use.Readings.Should().Equal(new CountedReading(house, "House meter", "sensor.energy"));
    }

    [Theory]
    [InlineData(null, 48, false)]
    [InlineData(60, 2, false)]
    [InlineData(60, 48, true)]
    public async Task A_detector_meter_is_left_out_of_the_draw_when_the_device_list_calls_it_silent(int? ownWindowSeconds, int hoursUnheard, bool silent)
    {
        var (house, kettle) = AddHouseMeterWithAKettleBehind();
        _deviceService.GetTypedDevicesBulkAsync(default, default!, default).ReturnsForAnyArgs(
        [
            Reporting(house, "Online", "sensor.power", 900) with
            {
                DeviceType = DeviceTypes.GasDetector,
                LastSeenAtUtc = _clock.UtcNow.AddHours(-hoursUnheard),
                FreshnessTtlSecondsOverride = ownWindowSeconds,
            },
            Reporting(kettle, "Online", "outlet.power.power", 40),
        ]);

        var draw = (await _service.GetMainMeterDevicesAsync(_userId)).Draw!;

        draw.Basis.Should().Be(silent ? HomeElectricityBasis.SubMeters : HomeElectricityBasis.MainMeters);
        draw.Readings.Should().Equal(silent
            ? new CountedReading(kettle, "Kettle", "outlet.power.power")
            : new CountedReading(house, "House meter", "sensor.power"));
    }

    [Fact]
    public async Task A_hidden_main_meter_is_neither_counted_nor_named()
    {
        var (house, kettle) = AddHouseMeterWithAKettleBehind();
        _dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(_userId, house, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        await _dbContext.SaveChangesAsync();

        var result = await FreshService(_clock).GetMainMeterDevicesAsync(_userId);

        foreach (var count in new[] { result.Draw!, result.Use! })
        {
            count.Basis.Should().Be(HomeElectricityBasis.AllDevices);
            count.SilentMains.Should().BeEmpty();
            count.Readings.Select(reading => reading.DeviceId).Should().Contain(kettle).And.NotContain(house);
        }
    }

    [Fact]
    public async Task Outside_the_access_window_the_use_still_counts_the_main_meter_alone()
    {
        var (house, _) = AddHouseMeterWithAKettleBehind();
        var wednesdayAfternoon = new TestClock(new DateTimeOffset(2026, 11, 18, 15, 0, 0, TimeSpan.Zero));
        _dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), _userId, house, DayOfWeek.Wednesday, new TimeOnly(11, 0), new TimeOnly(13, 0)));
        await _dbContext.SaveChangesAsync();

        var result = await FreshService(wednesdayAfternoon).GetMainMeterDevicesAsync(_userId);

        result.Mains.Should().BeEmpty();
        result.Draw!.Readings.Select(reading => reading.DeviceId).Should().NotContain(house);
        result.Use!.Readings.Select(reading => reading.DeviceId).Should().Equal(house);
    }

    private UtilityMeterService FreshService(ISystemClock clock) =>
        new(_dbContext, clock, TestAccessContexts.Create(_dbContext, Substitute.For<IAuthorizationService>()), _revalidator, _sourceGuard, _deviceService);

    private Task<(UtilityMeterService Service, Guid DeviceId)> ArrangePropertySourceAsync(
        params (string Key, string? Unit)[] capabilities) =>
        ArrangePropertySourceAsync(_roomId, capabilities);

    private async Task<(UtilityMeterService Service, Guid DeviceId)> ArrangePropertySourceAsync(
        Guid? roomId,
        params (string Key, string? Unit)[] capabilities)
    {
        if (roomId.HasValue && !await _dbContext.Rooms.AnyAsync(r => r.Id == roomId.Value))
        {
            _dbContext.Rooms.Add(new Room(roomId.Value, Guid.NewGuid(), "Kitchen", 0, null, _clock.UtcNow));
        }

        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{deviceId:N}", "Sensor", "1.0", _clock.UtcNow);
        var device = new LogicalDevice(deviceId, "Sensor", "Energy Sensor", roomId, source, _clock.UtcNow);
        _dbContext.LogicalDevices.Add(device);
        foreach (var (key, unit) in capabilities)
        {
            _dbContext.Add(new DeviceCapability(Guid.NewGuid(), deviceId, key, key, isControllable: false, unit));
        }

        await _dbContext.SaveChangesAsync();

        var authorizationService = Substitute.For<IAuthorizationService>();
        var service = new UtilityMeterService(
            _dbContext,
            _clock,
            TestAccessContexts.Create(_dbContext, authorizationService), _revalidator, _sourceGuard, _deviceService);

        return (service, deviceId);
    }

    private CreateUtilityMeterRequest CreateRequest(Guid? locationId = null, Guid? parentMeterId = null) => new(
        "Main Electricity",
        "Electricity",
        _sourceDeviceId,
        "energy_import",
        "kWh",
        "CumulativeCounter",
        locationId,
        parentMeterId,
        true,
        null);

    private static IMeterSourceWriteGuard PassingGuard()
    {
        var guard = Substitute.For<IMeterSourceWriteGuard>();
        guard.WriteAsync(Arg.Any<Guid>(), Arg.Any<Func<Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<Task>>()());
        return guard;
    }

    private static UpdateUtilityMeterRequest UpdateRequest(Guid sourceDeviceId, Guid? locationId = null, Guid? parentMeterId = null) => new(
        "Main Electricity",
        "Electricity",
        sourceDeviceId,
        "energy_import",
        "kWh",
        "CumulativeCounter",
        locationId,
        parentMeterId,
        true,
        null);
}
