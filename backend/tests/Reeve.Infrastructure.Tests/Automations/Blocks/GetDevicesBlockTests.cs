using Reeve.Contracts.Devices;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class GetDevicesBlockTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-18T10:00:00Z");
    private static readonly Guid HomeId = Guid.NewGuid();

    [Fact]
    public async Task Unresolvable_room_throws_typed_exception()
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        SeedDevice(db, "Light", officeId);
        SeedDevice(db, "Lock", roomId: null);

        var act = () => Execute(db, new Dictionary<string, object?> { ["Room"] = "not-a-guid" });

        await act.Should().ThrowAsync<GetDevicesBlockException>();
    }

    [Fact]
    public async Task Unresolvable_room_number_dictionary_throws_typed_exception()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);

        var dict = new Dictionary<string, JsonElement>
        {
            ["Id"] = JsonElement.Parse("42"),
        };
        var act = () => Execute(db, new Dictionary<string, object?> { ["Room"] = dict });

        await act.Should().ThrowAsync<GetDevicesBlockException>();
    }

    [Fact]
    public async Task Unresolvable_room_unsupported_type_throws_typed_exception()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);

        var act = () => Execute(db, new Dictionary<string, object?> { ["Room"] = 123 });

        await act.Should().ThrowAsync<GetDevicesBlockException>();
    }

    [Fact]
    public async Task Unresolvable_devicetype_throws_typed_exception()
    {
        using var db = CreateDb();
        SeedDevice(db, "Light", roomId: null);
        SeedDevice(db, "Lock", roomId: null);

        var act = () => Execute(db, new Dictionary<string, object?> { ["DeviceType"] = 7 });

        await act.Should().ThrowAsync<GetDevicesBlockException>();
    }

    [Fact]
    public async Task Null_room_does_not_throw_and_does_not_filter()
    {
        using var db = CreateDb();
        var officeId = SeedRoom(db, "Office");
        var inRoom = SeedDevice(db, "Light", officeId);
        var noRoom = SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["Room"] = null });

        Devices(result).Select(d => d.Id).Should().BeEquivalentTo(new[] { inRoom, noRoom });
    }

    [Fact]
    public async Task Absent_filters_do_not_throw_and_return_all()
    {
        using var db = CreateDb();
        var a = SeedDevice(db, "Light", roomId: null);
        var b = SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?>());

        Devices(result).Select(d => d.Id).Should().BeEquivalentTo(new[] { a, b });
    }

    [Fact]
    public async Task Null_devicetype_does_not_throw_and_does_not_filter()
    {
        using var db = CreateDb();
        var light = SeedDevice(db, "Light", roomId: null);
        var lockDev = SeedDevice(db, "Lock", roomId: null);

        var result = await Execute(db, new Dictionary<string, object?> { ["DeviceType"] = null });

        Devices(result).Select(d => d.Id).Should().BeEquivalentTo(new[] { light, lockDev });
    }

    [Fact]
    public async Task Devices_the_workflow_owner_may_not_view_are_left_out()
    {
        using var db = CreateDb();
        var visible = SeedDevice(db, "Light", roomId: null);
        var hidden = SeedDevice(db, "Lock", roomId: null);

        var result = await new GetDevicesBlock().ExecuteAsync(
            new Dictionary<string, object?>(), CreateContext(db, hidden), CancellationToken.None);

        Devices(result).Select(d => d.Id).Should().Equal(visible);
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
