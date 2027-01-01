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
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveCommandLogTests : IAsyncLifetime
{
    private readonly LiveDeviceWorld world = new();

    public ValueTask InitializeAsync() => world.InitializeAsync();

    public ValueTask DisposeAsync() => world.DisposeAsync();

    [Fact]
    public async Task Both_device_pages_show_a_finished_command_once_and_name_its_sender_only_to_those_who_may_see_it()
    {
        var device = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor());
        var userId = await world.SeedMemberAsync(name: "Sender");
        var otherId = await world.SeedMemberAsync(name: "Other");
        var auditorId = await world.SeedAuditReaderAsync();
        await using var database = world.Database();
        var writer = world.CommandLog;

        var response = await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States)
            .SendCanonicalCommandToSourceAsync(userId, device.SourceId,
                new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]));

        (await database.DeviceCommandLogs.AsNoTracking().CountAsync()).Should().Be(0);
        await AssertShownToEachReaderAsync();
        await writer.FlushAsync(CancellationToken.None);
        (await database.DeviceCommandLogs.AsNoTracking().CountAsync()).Should().Be(1);
        await AssertShownToEachReaderAsync();
        (await database.AuditEntries.AsNoTracking().CountAsync()).Should().Be(0);

        async Task AssertShownToEachReaderAsync()
        {
            await AssertShownOnceAsync(device, userId, response.CommandLogId, "Sender");
            await AssertShownOnceAsync(device, otherId, response.CommandLogId, null);
            await AssertShownOnceAsync(device, auditorId, response.CommandLogId, "Sender");
        }
    }

    [Fact]
    public async Task The_grain_keeps_the_newest_twenty_finished_commands_with_no_time_limit()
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
        world.Time.Advance(TimeSpan.FromDays(1));
        var later = (await grain.ReadAsync([device.SourceId])).FinishedCommands;

        held.Should().BeEquivalentTo(commands.Skip(1));
        later.Should().BeEquivalentTo(commands.Skip(1));
    }

    [Fact]
    public async Task A_grain_that_wakes_holds_the_stored_commands_of_its_device()
    {
        var device = await world.SeedAsync(TestLamps.Light());
        var rows = Enumerable.Range(0, 21).Select(second =>
        {
            var row = new DeviceCommandLog(
                Guid.NewGuid(), device.DeviceId, null, "light.isOn", null, CommandExecutionStatus.Pending,
                DeviceRows.Start.AddSeconds(second), device.SourceId);
            row.Complete(CommandExecutionStatus.Accepted, DeviceRows.Start.AddSeconds(second), null);
            return row;
        }).ToArray();
        await using var database = world.Database();
        database.DeviceCommandLogs.AddRange(rows);
        await database.SaveChangesAsync();

        var held = (await world.Grain(device.DeviceId).ReadAsync([device.SourceId])).FinishedCommands;

        held.Should().Equal(rows.Skip(1).Select(FinishedDeviceCommand.Of));
    }

    private async Task AssertShownOnceAsync(SeededDevice device, Guid userId, Guid commandId, string? sender)
    {
        await using var database = world.Database();
        var authorization = world.Authorization(database);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var logical = await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States)
            .GetTypedDeviceAsync(userId, device.DeviceId);
        var physical = await new PhysicalDeviceService(
                database, world.Clock, accessor, authorization,
                TestAccessContexts.Create(database, authorization, accessor),
                LiveDeviceWorld.Plugin(device).Manager, TestSessionLoss.None(), world.States, PluginViews.Over(database))
            .GetPhysicalDeviceAsync(userId, device.SourceId);

        var bulk = await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States)
            .GetTypedDevicesBulkAsync(userId, [device.DeviceId]);

        logical.RecentCommands.Should().ContainSingle(command => command.Id == commandId)
            .Which.RequestedBy.Should().Be(sender);
        bulk.Should().ContainSingle().Which.RecentCommands.Should().ContainSingle(command => command.Id == commandId)
            .Which.RequestedBy.Should().Be(sender);
        physical.RecentCommands.Should().ContainSingle(command => command.Id == commandId)
            .Which.RequestedBy.Should().Be(sender);
    }
}
