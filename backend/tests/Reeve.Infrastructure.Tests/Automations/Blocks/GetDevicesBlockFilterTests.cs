using Reeve.Contracts.Devices;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Xunit;
using ReeveWorkflow.Abstractions;
using Reeve.Infrastructure.Automations;
using RoomRef = Reeve.Contracts.Household.RoomRef;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class GetDevicesBlockFilterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-18T10:00:00Z");
    private static readonly Guid HomeId = Guid.NewGuid();

    [Fact]
    public async Task GetDevices_with_no_inputs_returns_all_devices()
    {
        using var db = CreateDb();
        var a = SeedDevice(db, "Light", roomId: null);
        var b = SeedDevice(db, "Lock", roomId: null);
        var c = SeedDevice(db, "Switch", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?>());

        var devices = Devices(result);
        devices.Should().HaveCount(3);
        devices.Select(d => d.Id).Should().BeEquivalentTo(new[] { a, b, c });
    }

    [Fact]
    public async Task GetDevices_output_uses_the_Devices_key_only()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?>());

        result.Keys.Should().BeEquivalentTo(new[] { "Devices" });
        result["Devices"].Should().BeAssignableTo<IEnumerable<DeviceRef>>();
    }

    [Fact]
    public async Task GetDevices_returns_empty_collection_when_no_devices_exist()
    {
        using var db = CreateDb();

        var result = await Execute(db, new Dictionary<string, object?>());

        Devices(result).Should().BeEmpty();
    }

    [Fact]
    public async Task GetDevices_with_null_Room_input_does_not_filter()
    {
        using var db = CreateDb();
        var roomId = SeedRoom(db, "Office");
        var inRoom = SeedDevice(db, "Light", roomId);
        var noRoom = SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["Room"] = null });

        Devices(result).Select(d => d.Id).Should().BeEquivalentTo(new[] { inRoom, noRoom });
    }

    [Fact]
    public async Task GetDevices_filters_by_a_Room_record()
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        var bedroomId = SeedRoom(db, "Bedroom");
        var inOffice = SeedDevice(db, "Light", officeId);
        SeedDevice(db, "Lock", bedroomId);
        SeedDevice(db, "Switch", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["Room"] = new RoomRef(officeId) });

        Devices(result).Select(d => d.Id).Should().ContainSingle().Which.Should().Be(inOffice);
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("string")]
    [InlineData("int")]
    public async Task GetDevices_refuses_a_Room_that_is_not_a_Room_record(string shape)
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        SeedDevice(db, "Light", officeId);
        object room = shape switch
        {
            "guid" => officeId,
            "string" => officeId.ToString(),
            _ => 123,
        };

        var act = () => Execute(db, new Dictionary<string, object?> { ["Room"] = room });

        await act.Should().ThrowAsync<GetDevicesBlockException>();
    }

    [Fact]
    public async Task GetDevices_with_Room_that_matches_nothing_returns_empty()
    {
        using var db = CreateDb();
        SeedRoom(db, "Office");
        SeedDevice(db, "Light", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["Room"] = new RoomRef(Guid.NewGuid()) });

        Devices(result).Should().BeEmpty();
    }

    [Fact]
    public async Task GetDevices_filters_by_DeviceType()
    {
        using var db = CreateDb();
        var light1 = SeedDevice(db, "Light", roomId: null);
        var light2 = SeedDevice(db, "Light", roomId: null);
        SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["DeviceType"] = "Light" });

        Devices(result).Select(d => d.Id).Should().BeEquivalentTo(new[] { light1, light2 });
    }

    [Fact]
    public async Task GetDevices_DeviceType_match_is_case_sensitive()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["DeviceType"] = "light" });

        Devices(result).Should().BeEmpty();
    }

    [Fact]
    public async Task GetDevices_with_DeviceType_that_matches_nothing_returns_empty()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);
        SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["DeviceType"] = "Thermostat" });

        Devices(result).Should().BeEmpty();
    }

    [Fact]
    public async Task GetDevices_with_non_string_DeviceType_fails_closed()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);
        SeedDevice(db, "Lock", roomId: null);

        var act = () => Execute(db, new Dictionary<string, object?> { ["DeviceType"] = 7 });

        await act.Should().ThrowAsync<GetDevicesBlockException>();
    }

    [Fact]
    public async Task GetDevices_with_null_DeviceType_does_not_filter()
    {
        using var db = CreateDb();
        var light = SeedDevice(db, "Light", roomId: null);
        var lockDev = SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["DeviceType"] = null });

        Devices(result).Select(d => d.Id).Should().BeEquivalentTo(new[] { light, lockDev });
    }

    [Fact]
    public async Task GetDevices_applies_Room_and_DeviceType_filters_together()
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        var bedroomId = SeedRoom(db, "Bedroom");

        var officeLight = SeedDevice(db, "Light", officeId);
        SeedDevice(db, "Lock", officeId);
        SeedDevice(db, "Light", bedroomId);
        SeedDevice(db, "Light", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?>
        {
            ["Room"] = new RoomRef(officeId),
            ["DeviceType"] = "Light",
        });

        Devices(result).Select(d => d.Id).Should().ContainSingle().Which.Should().Be(officeLight);
    }

    [Fact]
    public async Task GetDevices_combined_filters_return_empty_when_no_device_matches_both()
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        var bedroomId = SeedRoom(db, "Bedroom");

        SeedDevice(db, "Lock", officeId);
        SeedDevice(db, "Light", bedroomId);

        var result = await Execute(db, new Dictionary<string, object?>
        {
            ["Room"] = new RoomRef(officeId),
            ["DeviceType"] = "Light",
        });

        Devices(result).Should().BeEmpty();
    }

    [Fact]
    public void GetDevicesFactory_declares_optional_Room_and_DeviceType_inputs()
    {
        var factory = new GetDevicesBlockFactory();

        factory.BlockTypeId.Should().Be("GetDevices");

        var room = factory.Inputs.Single(p => p.Name == "Room");
        room.Type.Should().Be(ReevePorts.Room);
        room.IsRequired.Should().BeFalse();

        var deviceType = factory.Inputs.Single(p => p.Name == "DeviceType");
        deviceType.Type.Should().Be(PortValueType.String);
        deviceType.IsRequired.Should().BeFalse();
    }

    [Fact]
    public void GetDevicesFactory_declares_a_single_Devices_collection_output()
    {
        var factory = new GetDevicesBlockFactory();

        var output = factory.Outputs.Single();
        output.Name.Should().Be("Devices");
        output.Type.Should().Be(ReevePorts.Devices);
    }

    [Fact]
    public async Task The_devices_output_is_written_as_the_device_ids()
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        var deviceId = SeedDevice(db, "Light", officeId);

        var result = await Execute(db, new Dictionary<string, object?>());

        JsonSerializer.Serialize(result["Devices"]).Should().Be($$"""["{{deviceId:D}}"]""");
    }

    [Fact]
    public async Task GetRooms_outputs_the_room_records_in_sort_order()
    {
        using var db = CreateDb();
        var second = Guid.NewGuid();
        var first = Guid.NewGuid();
        db.Rooms.Add(new Room(second, HomeId, "Kitchen", sortOrder: 2, icon: "chef", Now));
        db.Rooms.Add(new Room(first, HomeId, "Hall", sortOrder: 1, icon: null, Now));
        db.SaveChanges();

        var result = await new GetRoomsBlock().ExecuteAsync(
            new Dictionary<string, object?>(), CreateContext(db), CancellationToken.None);

        result["Rooms"].Should().BeAssignableTo<IEnumerable<RoomRef>>().Which.Should()
            .Equal(new RoomRef(first), new RoomRef(second));
        JsonSerializer.Serialize(result["Rooms"]).Should().Be($$"""["{{first:D}}","{{second:D}}"]""");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetDevices_filters_by_a_room_GetRooms_output(bool readBackAfterAResume)
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        var inOffice = SeedDevice(db, "Light", officeId);
        SeedDevice(db, "Lock", roomId: null);

        var rooms = await new GetRoomsBlock().ExecuteAsync(
            new Dictionary<string, object?>(), CreateContext(db), CancellationToken.None);
        var room = ((IEnumerable<RoomRef>)rooms["Rooms"]!).Single();
        if (readBackAfterAResume)
        {
            room = JsonSerializer.Deserialize<RoomRef>(JsonSerializer.Serialize(room))!;
        }

        var result = await Execute(db, new Dictionary<string, object?> { ["Room"] = room });

        Devices(result).Select(d => d.Id).Should().ContainSingle().Which.Should().Be(inOffice);
    }

    private static async Task<IReadOnlyDictionary<string, object?>> Execute(
        ReeveDbContext db, IReadOnlyDictionary<string, object?> inputs)
        => await new GetDevicesBlock().ExecuteAsync(inputs, CreateContext(db), CancellationToken.None);

    private static List<DeviceRef> Devices(IReadOnlyDictionary<string, object?> result)
        => result["Devices"].Should().BeAssignableTo<IEnumerable<DeviceRef>>().Subject.ToList();

    private static ReeveDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static Guid SeedRoom(ReeveDbContext db, string name)
    {
        var id = Guid.NewGuid();
        db.Rooms.Add(new Room(id, HomeId, name, sortOrder: 0, icon: null, Now));
        db.SaveChanges();
        return id;
    }

    private static Guid SeedDevice(ReeveDbContext db, string deviceType, Guid? roomId)
    {
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{deviceId:N}", deviceType, "1.0", Now);
        var device = new LogicalDevice(deviceId, deviceType, $"Device {deviceId:N}", roomId, source, Now);
        db.LogicalDevices.Add(device);
        db.SaveChanges();
        return deviceId;
    }

    private static WorkflowBlockContext CreateContext(ReeveDbContext db, params Guid[] hiddenFromOwner)
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(ReeveDbContext)).Returns(db);
        var authorization = PropertyBlockTestSupport.OwnerAccess(hiddenFromOwner);
        services.GetService(typeof(Reeve.Application.Authorization.IAuthorizationService)).Returns(authorization);
        return new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = Substitute.For<ILogger>(),
            Services = services,
        };
    }
}
