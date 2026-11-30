using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class EntityInvariantTests
{
    [Fact]
    public void NormalizeUserName_trims_and_uppercases()
    {
        var normalized = User.NormalizeUserName("  Admin.User ");

        normalized.Should().Be("ADMIN.USER");
    }

    [Fact]
    public void Home_constructor_rejects_blank_name()
    {
        var action = () => new Home(Guid.NewGuid(), " ", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Home_and_room_update_metadata()
    {
        var home = new Home(Guid.NewGuid(), "House", DateTimeOffset.UtcNow);
        var room = new Room(Guid.NewGuid(), home.Id, "Kitchen", 1, " kitchen ", DateTimeOffset.UtcNow);

        home.Rename(" Home ");
        room.UpdateMetadata(" Living room ", 2, " ");

        home.Name.Should().Be("Home");
        room.Name.Should().Be("Living room");
        room.SortOrder.Should().Be(2);
        room.Icon.Should().BeNull();
    }

    [Fact]
    public void LogicalDevice_updates_assignment_and_availability()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "zigbee/device-1", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);
        var roomId = Guid.NewGuid();

        device.Rename(" Desk lamp ", now.AddMinutes(1));
        device.UpdatedAtUtc.Should().Be(now.AddMinutes(1));
        device.AssignRoom(roomId, now.AddMinutes(2));
        device.UpdatedAtUtc.Should().Be(now.AddMinutes(2));
        device.RecordSourceHealth(source.Id, SourceHealth.Online, now.AddMinutes(4));

        device.FriendlyName.Should().Be("Desk lamp");
        device.RoomId.Should().Be(roomId);
        device.Availability.Should().Be(DeviceAvailability.Online);
        device.UpdatedAtUtc.Should().Be(now.AddMinutes(4));
    }

    [Fact]
    public void DeviceCurrentState_update_replaces_raw_payload_and_timestamps()
    {
        var state = new DeviceCurrentState(Guid.NewGuid(), JsonDocument.Parse("{\"state\":\"on\"}"), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(5);

        state.Update(null, updatedAt, updatedAt.AddMinutes(1));

        state.RawPayloadJson.Should().BeNull();
        state.CapturedAtUtc.Should().Be(updatedAt);
        state.LastSeenAtUtc.Should().Be(updatedAt.AddMinutes(1));
    }

    [Fact]
    public void DeviceCommandLog_complete_updates_status_and_failure_reason()
    {
        var command = new DeviceCommandLog(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "toggle", "{}", CommandExecutionStatus.Pending, DateTimeOffset.UtcNow);
        var completedAt = DateTimeOffset.UtcNow.AddMinutes(1);

        command.Complete(CommandExecutionStatus.Failed, completedAt, " timeout ");

        command.Status.Should().Be(CommandExecutionStatus.Failed);
        command.CompletedAtUtc.Should().Be(completedAt);
        command.FailureReason.Should().Be("timeout");
    }
}
