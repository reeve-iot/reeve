using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using ReeveWorkflow.Abstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;
using SourceHealth = Reeve.Domain.Entities.SourceHealth;
using SqlLog = Reeve.Infrastructure.IntegrationTests.CommandCounter;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceFactsReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private static readonly CanonicalDeviceCommandRequest TurnOn =
        new(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);

    private sealed record Source(Guid Id, Guid PluginInstanceId, string ExternalId);

    private sealed record Lamp(Guid DeviceId, Source First, Source Second);

    [Fact]
    public async Task The_view_the_light_query_and_the_loaded_device_give_the_same_facts()
    {
        var lamp = await SeedAsync(secondHealth: SourceHealth.Offline);
        await using var database = world.Database();

        var view = await DeviceIngestView.LoadAsync(database, lamp.DeviceId, CancellationToken.None);
        var light = await DeviceFacts.LoadAsync(
            database.LogicalDevices.Where(device => device.Id == lamp.DeviceId), CancellationToken.None);
        var loaded = DeviceFacts.Of(await database.LogicalDevices
            .AsNoTracking()
            .Include(device => device.Sources)
            .ThenInclude(source => source.CurrentState)
            .SingleAsync(device => device.Id == lamp.DeviceId));

        light!.ActiveSourceId.Should().Be(lamp.First.Id);
        light.Sources.Should().HaveCount(2);
        light.SourceOf(lamp.Second.Id)!.Health.Should().Be(SourceHealth.Offline);
        light.SourceOf(lamp.First.Id)!.Descriptor.Should().NotBeNull();
        Comparable(view!).Should().BeEquivalentTo(Comparable(light));
        Comparable(loaded).Should().BeEquivalentTo(Comparable(light));
    }

    [Fact]
    public async Task A_command_reads_the_device_once_and_no_state_documents()
    {
        var lamp = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        var log = new SqlLog();
        await using var database = world.Database(log);
        var (manager, sent) = Plugins(lamp);

        await world.DeviceService(database, manager, world.States)
            .SendCanonicalCommandAsync(userId, lamp.DeviceId, TurnOn);

        sent.Should().Equal(lamp.First.ExternalId);
        DeviceReads(log).Should().ContainSingle().Which.Should()
            .Contain("capability_descriptor_json").And.NotContain("raw_payload_json").And.NotContain("typed_state_json");
    }

    [Fact]
    public async Task A_command_right_after_a_switch_on_another_replica_goes_to_the_new_source()
    {
        var lamp = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(world.States);
        using var views = world.IngestViews(services);
        await views.GetAsync(lamp.DeviceId, CancellationToken.None);
        await ChangeElsewhereAsync(lamp, device => device.RecordSourceHealth(lamp.First.Id, SourceHealth.Offline, DeviceRows.Start));
        await using var database = world.Database();
        var (manager, sent) = Plugins(lamp);

        await world.DeviceService(database, manager, world.States)
            .SendCanonicalCommandAsync(userId, lamp.DeviceId, TurnOn);

        (await views.GetAsync(lamp.DeviceId, CancellationToken.None))!.ActiveSourceId.Should().Be(lamp.First.Id);
        sent.Should().Equal(lamp.Second.ExternalId);
    }

    [Fact]
    public async Task A_command_right_after_a_priority_change_on_another_replica_goes_to_the_new_source()
    {
        var lamp = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(world.States);
        using var views = world.IngestViews(services);
        await views.GetAsync(lamp.DeviceId, CancellationToken.None);
        await ChangeElsewhereAsync(lamp, device => device.ReorderPriorities([lamp.Second.Id, lamp.First.Id], DeviceRows.Start));
        await using var database = world.Database();
        var (manager, sent) = Plugins(lamp);

        await world.DeviceService(database, manager, world.States)
            .SendCanonicalCommandAsync(userId, lamp.DeviceId, TurnOn);

        (await views.GetAsync(lamp.DeviceId, CancellationToken.None))!.ActiveSourceId.Should().Be(lamp.First.Id);
        sent.Should().Equal(lamp.Second.ExternalId);
    }

    [Theory]
    [InlineData(true, false, "This device is retired; replaced by Replacement.")]
    [InlineData(false, false, "This device is retired; the replacement was removed.")]
    [InlineData(true, true, "This device is retired; replaced by another device.")]
    public async Task A_retired_device_refuses_a_command_naming_what_replaced_it(
        bool replacementExists, bool replacementHidden, string refusal)
    {
        var userId = await world.SeedMemberAsync();
        var replacementId = replacementExists ? (await SeedAsync(name: "Replacement")).DeviceId : Guid.NewGuid();
        var deviceId = await SeedRetiredAsync(replacementId);
        if (replacementHidden)
        {
            await using var hiding = world.Database();
            hiding.DeviceAccessOverrides.Add(
                new DeviceAccessOverride(userId, replacementId, DeviceAccessOverrideMode.Hidden, DeviceRows.Start));
            await hiding.SaveChangesAsync();
        }

        await using var database = world.Database();
        var service = world.DeviceService(database, Substitute.For<IPluginInstanceManager>(), world.States);

        var asked = () => service.SendCanonicalCommandAsync(userId, deviceId, TurnOn);
        var bypassing = () => service.SendCanonicalCommandBypassingAccessAsync(userId, deviceId, TurnOn);

        (await asked.Should().ThrowAsync<InvalidDeviceCommandException>()).Which.Message.Should().Be(refusal);
        await bypassing.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("This device is retired.");
    }

    [Fact]
    public async Task A_command_from_values_to_a_source_reads_the_device_once()
    {
        var lamp = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        var log = new SqlLog();
        await using var database = world.Database(log);
        var (manager, sent) = Plugins(lamp);

        await world.DeviceService(database, manager, world.States).SendCanonicalCommandFromValuesToSourceAsync(
            userId, lamp.Second.Id,
            new Dictionary<string, JsonElement> { ["light.isOn"] = JsonSerializer.SerializeToElement(true) });

        sent.Should().Equal(lamp.Second.ExternalId);
        DeviceReads(log).Should().ContainSingle();
    }

    [Fact]
    public async Task Setting_a_property_reads_the_device_once()
    {
        var lamp = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        var log = new SqlLog();
        await using var database = world.Database(log);
        var (manager, sent) = Plugins(lamp);
        var deviceService = world.DeviceService(database, manager, world.States);
        await using var services = world.Services(world.States, more =>
        {
            more.AddScoped(_ => world.Database(log));
            more.AddSingleton<IDeviceService>(deviceService);
        });
        using var views = world.IngestViews(services);
        await views.GetAsync(lamp.DeviceId, CancellationToken.None);
        var warmed = DeviceReads(log).Count;
        await SetLightOnAsync(lamp, userId, views, deviceService);

        sent.Should().Equal(lamp.First.ExternalId);
        (DeviceReads(log).Count - warmed).Should().Be(1);
    }

    [Fact]
    public async Task Setting_a_property_of_a_device_deleted_on_another_replica_fails_as_not_found()
    {
        var lamp = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        var (manager, sent) = Plugins(lamp);
        await using var services = world.Services(world.States);
        using var views = world.IngestViews(services);
        await views.GetAsync(lamp.DeviceId, CancellationToken.None);
        await using (var elsewhere = world.Database())
        {
            var device = await elsewhere.LogicalDevices
                .Include(entity => entity.Sources)
                .ThenInclude(source => source.CurrentState)
                .SingleAsync(entity => entity.Id == lamp.DeviceId);
            elsewhere.DeviceSources.RemoveRange(device.Sources);
            elsewhere.LogicalDevices.Remove(device);
            await elsewhere.SaveChangesAsync();
        }

        var act = () => SetLightOnAsync(lamp, userId, views, world.DeviceService(database, manager, world.States));

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
        sent.Should().BeEmpty();
    }

    private static Task SetLightOnAsync(Lamp lamp, Guid userId, DeviceIngestViewCache views, IDeviceService deviceService)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(views);
        provider.GetService(typeof(IDeviceService)).Returns(deviceService);
        return new SetPropertyBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Target"] = new PropertyRef(lamp.DeviceId, "light.isOn"), ["Value"] = true },
            new WorkflowBlockContext
            {
                ExecutionId = Guid.NewGuid(),
                UserId = userId,
                Logger = Substitute.For<ILogger>(),
                Services = provider,
                Types = new Dictionary<string, ClosedPortType>(),
            },
            CancellationToken.None);
    }

    private static object Comparable(DeviceFacts facts) => new
    {
        facts.Id,
        facts.DeviceType,
        facts.RetiredAtUtc,
        facts.FreshnessTtlSecondsOverride,
        Sources = facts.Sources.OrderBy(source => source.Priority).ToArray(),
        facts.ActiveSourceId,
    };

    private static IReadOnlyList<string> DeviceReads(SqlLog log) =>
        [.. log.Commands.Where(sql => sql.Contains("logical_devices", StringComparison.Ordinal)
            || sql.Contains("device_sources", StringComparison.Ordinal))];

    private static (IPluginInstanceManager Manager, List<string> Sent) Plugins(Lamp lamp)
    {
        var sent = new List<string>();
        var manager = Substitute.For<IPluginInstanceManager>();
        foreach (var source in new[] { lamp.First, lamp.Second })
        {
            var plugin = Substitute.For<IInputPlugin>();
            plugin.SupportsTypedCommands.Returns(true);
            plugin.SendDeviceCommandAsync(Arg.Do<string>(sent.Add), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
            manager.GetPluginTypeId(source.PluginInstanceId).Returns("test.plugin");
        }

        return (manager, sent);
    }

    private async Task<Lamp> SeedAsync(SourceHealth secondHealth = SourceHealth.Online, string name = "Lamp")
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]);
        var deviceId = Guid.NewGuid();
        await using var database = world.Database();
        var sources = new[] { NewSource(), NewSource() };
        foreach (var source in sources)
        {
            database.SeedPluginInstance(source.PluginInstanceId);
        }

        var device = new LogicalDevice(deviceId, "Light", name, null, sources[0], DeviceRows.Start);
        device.AttachSource(sources[1], DeviceRows.Start);
        device.RecordSourceHealth(sources[1].Id, secondHealth, DeviceRows.Start);
        database.LogicalDevices.Add(device);
        foreach (var source in sources)
        {
            database.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, null, DeviceRows.Start, DeviceRows.Start, null,
                capabilityDescriptorJson: JsonDocument.Parse(LiveDeviceWorld.Json(descriptor))));
        }

        await database.SaveChangesAsync();
        return new Lamp(deviceId, Of(sources[0]), Of(sources[1]));

        static DeviceSource NewSource() =>
            new(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "Light", null, DeviceRows.Start);

        static Source Of(DeviceSource source) => new(source.Id, source.PluginInstanceId, source.ExternalId);
    }

    private async Task<Guid> SeedRetiredAsync(Guid replacementId)
    {
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        await using var database = world.Database();
        database.SeedPluginInstance(instanceId);
        var source = new DeviceSource(instanceId, Guid.NewGuid().ToString("N"), "Light", null, DeviceRows.Start);
        var device = new LogicalDevice(deviceId, "Light", "Retired", null, source, DeviceRows.Start);
        device.ReleaseReplacedSource(source.Id, replacementId, DeviceRows.Start);
        database.LogicalDevices.Add(device);
        await database.SaveChangesAsync();
        return deviceId;
    }

    private async Task ChangeElsewhereAsync(Lamp lamp, Action<LogicalDevice> change)
    {
        await using var database = world.Database();
        var device = await database.LogicalDevices
            .Include(entity => entity.Sources)
            .SingleAsync(entity => entity.Id == lamp.DeviceId);
        change(device);
        await database.SaveChangesAsync();
    }
}
