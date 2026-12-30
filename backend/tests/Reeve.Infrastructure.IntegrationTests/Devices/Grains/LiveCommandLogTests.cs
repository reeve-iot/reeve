using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveCommandLogTests : IAsyncLifetime
{
    private readonly LiveDeviceWorld world = new();

    public ValueTask InitializeAsync() => world.InitializeAsync();

    public ValueTask DisposeAsync() => world.DisposeAsync();

    [Fact]
    public async Task Both_device_pages_show_a_finished_command_with_its_sender_before_the_flush_and_once_after_it()
    {
        var device = await world.SeedAsync(TestLamps.Light());
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        var writer = world.CommandLog;

        var response = await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States)
            .SendCanonicalCommandToSourceAsync(userId, device.SourceId,
                new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]));

        (await database.DeviceCommandLogs.AsNoTracking().CountAsync()).Should().Be(0);
        await AssertShownOnceAsync(device, userId, response.CommandLogId);
        await writer.FlushAsync(CancellationToken.None);
        (await database.DeviceCommandLogs.AsNoTracking().CountAsync()).Should().Be(1);
        await AssertShownOnceAsync(device, userId, response.CommandLogId);
        (await database.AuditEntries.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_grain_keeps_the_newest_twenty_finished_commands_for_ten_seconds()
    {
        var device = await world.SeedAsync(TestLamps.Light());
        var grain = world.Grain(device.DeviceId);
        var commands = Enumerable.Range(0, 21).Select(second => new FinishedDeviceCommand(
            Guid.NewGuid(), null, null, "light.isOn", null, CommandExecutionStatus.Accepted, null,
            DeviceRows.Start.AddSeconds(second), DeviceRows.Start.AddSeconds(second))).ToArray();
        foreach (var command in commands)
        {
            await grain.FinishedAsync(command);
        }

        var held = (await grain.ReadAsync([device.SourceId])).FinishedCommands;
        world.Time.Advance(TimeSpan.FromSeconds(10));
        var later = (await grain.ReadAsync([device.SourceId])).FinishedCommands;

        held.Should().BeEquivalentTo(commands.Skip(1));
        later.Should().BeEmpty();
    }

    private async Task AssertShownOnceAsync(SeededDevice device, Guid userId, Guid commandId)
    {
        await using var database = world.Database();
        var authorization = world.Authorization(database);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var logical = await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States)
            .GetTypedDeviceAsync(userId, device.DeviceId);
        var physical = await new PhysicalDeviceService(
                database, world.Clock, accessor, authorization,
                TestAccessContexts.Create(database, authorization, accessor),
                LiveDeviceWorld.Plugin(device).Manager, TestSessionLoss.None(), world.States)
            .GetPhysicalDeviceAsync(userId, device.SourceId);

        logical.RecentCommands.Should().ContainSingle(command => command.Id == commandId && command.RequestedBy == "Member");
        physical.RecentCommands.Should().ContainSingle(command => command.Id == commandId && command.RequestedBy == "Member");
    }
}
