using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Integrations;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Integrations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class ExplicitAppendDeviceModelTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private Guid? room;

    private sealed record Rig(string Name, DeviceSource Strip, Guid StripDevice, DeviceSource SourceA, Guid PlugA, Guid PlugB, Guid Automation, Guid Helper, Guid Room);

    [Fact]
    public async Task A_collapse_that_rewrites_a_trigger_appends_the_automation_once()
    {
        var rig = await SeedCollapseAsync();

        var entries = await CollapseAsync(rig);

        Of(entries, "automation").Should().Equal(rig.Automation.ToString());
    }

    [Fact]
    public async Task A_collapse_that_moves_a_helper_appends_the_helper_once()
    {
        var rig = await SeedCollapseAsync();

        var entries = await CollapseAsync(rig);

        Of(entries, "helper").Should().Equal(rig.Helper.ToString());
    }

    [Fact]
    public async Task A_collapse_that_moves_an_exposure_appends_matter_bridge_for_both_devices()
    {
        var rig = await SeedCollapseAsync();

        var entries = await CollapseAsync(rig);

        Of(entries, "matter_bridge").Should().BeEquivalentTo([rig.StripDevice.ToString(), rig.PlugA.ToString()], options => options.WithoutStrictOrdering());
        Of(entries, "matter_bridge").Should().HaveCount(2);
    }

    [Fact]
    public async Task A_collapse_that_carries_only_the_room_appends_the_new_device_once()
    {
        var rig = await SeedCollapseAsync(criticalKeys: false);

        var entries = await CollapseAsync(rig);

        Of(entries, "device").Count(key => key == rig.StripDevice.ToString()).Should().Be(1);
    }

    [Fact]
    public async Task A_collapse_that_carries_only_critical_keys_appends_the_new_device_once()
    {
        var rig = await SeedCollapseAsync(withRoom: false);

        var entries = await CollapseAsync(rig);

        Of(entries, "device").Count(key => key == rig.StripDevice.ToString()).Should().Be(1);
    }

    [Fact]
    public async Task A_collapse_that_carries_neither_room_nor_critical_keys_does_not_append_the_new_device()
    {
        var rig = await SeedCollapseAsync(withRoom: false, criticalKeys: false);

        var entries = await CollapseAsync(rig);

        Of(entries, "device").Should().NotContain(rig.StripDevice.ToString(), "the capture names the retired devices, not the one that took over");
    }

    [Fact]
    public async Task A_deferred_collapse_appends_what_it_rewrote_in_its_own_transaction()
    {
        var rig = await SeedCollapseAsync();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DeviceCurrentStates.Add(new DeviceCurrentState(rig.Strip.Id, null, Moment, Moment, capabilityDescriptorJson: Document(StripDescriptor())));
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedByServicesAsync(sp => Gate(sp).ApplyDeferredCollapseAsync(rig.Strip.Id, Request(rig), CancellationToken.None));

        Of(entries, "automation").Should().Equal(rig.Automation.ToString());
        Of(entries, "helper").Should().Equal(rig.Helper.ToString());
        Of(entries, "matter_bridge").Should().HaveCount(2);
        Of(entries, "device").Count(key => key == rig.StripDevice.ToString()).Should().Be(1);
    }

    [Fact]
    public async Task A_failed_append_leaves_the_deferred_collapse_undone()
    {
        var rig = await SeedCollapseAsync();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DeviceCurrentStates.Add(new DeviceCurrentState(rig.Strip.Id, null, Moment, Moment, capabilityDescriptorJson: Document(StripDescriptor())));
            await db.SaveChangesAsync();
        }

        var failed = await world.AppendFailsAsync(sp => Gate(sp).ApplyDeferredCollapseAsync(rig.Strip.Id, Request(rig), CancellationToken.None));

        failed.Should().BeTrue();
        (await world.ScalarAsync($"SELECT \"AttachedToLogicalDeviceId\" FROM automation.helpers WHERE \"Id\" = '{rig.Helper}'")).Should().Be(rig.PlugB);
    }

    [Fact]
    public async Task A_collapse_that_replaces_saved_time_windows_appends_the_user_once()
    {
        var rig = await SeedCollapseAsync(replacedWindows: true);

        var entries = await CollapseAsync(rig);

        Of(entries, "access").Should().Equal(world.UserId.ToString());
    }

    [Fact]
    public async Task A_failed_append_leaves_the_collapse_undone()
    {
        var rig = await SeedCollapseAsync();

        var failed = await world.AppendFailsAsync(sp => Gate(sp).ApplyCollapsingAsync(
            rig.Strip.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig), null, CancellationToken.None));

        failed.Should().BeTrue();
        (await world.ScalarAsync($"SELECT \"AttachedToLogicalDeviceId\" FROM automation.helpers WHERE \"Id\" = '{rig.Helper}'")).Should().Be(rig.PlugB);
    }

    [Fact]
    public async Task A_renumber_that_rewrites_a_trigger_appends_the_automation_once()
    {
        var (_, source, automation) = await SeedStripAsync();

        var entries = await world.CapturedByServicesAsync(sp => Gate(sp).ApplyAsync(
            source, ModelChangeOrigin.Discovery, Strip(4), CancellationToken.None));

        Of(entries, "automation").Should().Equal(automation.ToString());
    }

    [Fact]
    public async Task A_report_that_assigns_the_device_type_appends_the_device_once()
    {
        var id = Guid.NewGuid();
        var source = new DeviceSource(world.PluginInstanceId, $"typed-{id:N}", "Unknown", null, Moment);
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.LogicalDevices.Add(new LogicalDevice(id, "Unknown", "Typed", null, source, Moment));
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedByServicesAsync(sp => Gate(sp).ApplyAsync(
            source.Id, ModelChangeOrigin.Discovery,
            new CapabilityAvailabilityDescriptor(DeviceType.Switch, [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, true, "State")]),
            CancellationToken.None));

        Of(entries, "device").Should().Equal(id.ToString());
    }

    [Fact]
    public async Task A_report_that_types_an_unknown_second_source_of_a_typed_device_appends_the_device_once()
    {
        var id = Guid.NewGuid();
        var typed = new DeviceSource(world.PluginInstanceId, $"typed-a-{id:N}", "Switch", null, Moment);
        var second = new DeviceSource(world.PluginInstanceId, $"typed-b-{id:N}", "Unknown", null, Moment);
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = new LogicalDevice(id, "Switch", "Typed twice", null, typed, Moment);
            device.AttachSource(second, Moment.AddSeconds(1));
            db.LogicalDevices.Add(device);
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedByServicesAsync(sp => Gate(sp).ApplyAsync(
            second.Id, ModelChangeOrigin.Discovery, Switch(), CancellationToken.None));

        (await world.ScalarAsync($"SELECT \"DeviceType\" FROM core.device_sources WHERE \"Id\" = '{second.Id}'")).Should().Be("Switch");
        Of(entries, "device").Should().Equal(id.ToString());
    }

    [Fact]
    public async Task A_rehome_that_hands_over_the_exposure_appends_matter_bridge_for_both_devices()
    {
        var (device, source) = await SeedRehomedOutletAsync();

        var entries = await world.CapturedByServicesAsync(sp => Gate(sp).ApplyAsync(
            source, ModelChangeOrigin.Discovery, Switch(), CancellationToken.None));

        var bridge = Of(entries, "matter_bridge");
        bridge.Should().HaveCount(2).And.Contain(device.ToString());
    }

    [Fact]
    public async Task A_rehome_that_moves_a_helper_appends_the_helper_once()
    {
        var (device, source) = await SeedRehomedOutletAsync();
        var helper = await HelperOfAsync(device);

        var entries = await world.CapturedByServicesAsync(sp => Gate(sp).ApplyAsync(
            source, ModelChangeOrigin.Discovery, Switch(), CancellationToken.None));

        Of(entries, "helper").Should().Equal(helper.ToString());
    }

    [Fact]
    public async Task Releasing_the_exposure_of_a_removed_instance_appends_matter_bridge_for_each_device()
    {
        var owner = Guid.NewGuid();
        var device = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(owner, "release-plugin", "Release", true, Moment));
            await db.SaveChangesAsync();
            db.LogicalDevices.Add(new LogicalDevice(device, "Light", "Kept", null,
                new DeviceSource(world.PluginInstanceId, $"kept-{device:N}", "Light", null, Moment), Moment));
            await db.SaveChangesAsync();
            await seed.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>()
                .ReplacePluginKeysAsync(device, owner, """{"cloud":1}""", Moment, CancellationToken.None);
        }

        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IPluginManagementService>()
            .DeleteInstanceAsync(world.UserId, owner, CancellationToken.None));

        Of(entries, "matter_bridge").Should().Equal(device.ToString());
    }

    private static IReadOnlyList<string?> Of(IReadOnlyList<(string Type, string? Key)> entries, string type) =>
        entries.Where(entry => entry.Type == type).Select(entry => entry.Key).ToList();

    private static IDeviceModelGate Gate(IServiceProvider sp) => sp.GetRequiredService<IDeviceModelGate>();

    private Task<IReadOnlyList<(string Type, string? Key)>> CollapseAsync(Rig rig) => world.CapturedByServicesAsync(sp => Gate(sp).ApplyCollapsingAsync(
        rig.Strip.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig), null, CancellationToken.None));

    private static CollapseRequest Request(Rig rig) => new(rig.Strip.PluginInstanceId, rig.Strip.ExternalId,
        [new CollapseReplacement($"plug-a-{rig.Name}", null, null, rig.Strip.ExternalId, 1),
         new CollapseReplacement($"plug-b-{rig.Name}", null, null, rig.Strip.ExternalId, 2)], []);

    private static CapabilityAvailabilityDescriptor StripDescriptor() => new(DeviceType.Outlet,
    [
        new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(1, "sock-1", "Socket 1"), new ChannelDeclaration(2, "sock-2", "Socket 2")],
        },
    ]);

    private static CapabilityAvailabilityDescriptor Strip(int movedNumber) => new(DeviceType.Outlet,
    [
        new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(1, "sock-1", "Socket 1"), new ChannelDeclaration(movedNumber, "sock-3", "Socket")],
        },
    ]);

    private static CapabilityAvailabilityDescriptor Switch() =>
        new(DeviceType.Switch, [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, true, "State")]);

    private static JsonDocument Document(CapabilityAvailabilityDescriptor descriptor) =>
        JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);

    private async Task<Guid> RoomAsync(ReeveDbContext db)
    {
        if (room is { } existing) return existing;
        var home = Guid.NewGuid();
        var created = Guid.NewGuid();
        db.Homes.Add(new Home(home, $"Home {home:N}", Moment));
        await db.SaveChangesAsync();
        db.Rooms.Add(new Room(created, home, $"Room {created:N}", 0, "icon", Moment));
        await db.SaveChangesAsync();
        room = created;
        return created;
    }

    private async Task<Rig> SeedCollapseAsync(bool replacedWindows = false, bool withRoom = true, bool criticalKeys = true)
    {
        var name = Guid.NewGuid().ToString("N");
        var lightModel = Document(new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]));
        var strip = new DeviceSource(world.PluginInstanceId, $"strip-{name}", "Outlet", null, Moment);
        var sourceA = new DeviceSource(world.PluginInstanceId, $"plug-a-{name}", "Light", null, Moment);
        var sourceB = new DeviceSource(world.PluginInstanceId, $"plug-b-{name}", "Light", null, Moment);
        var (stripDevice, plugA, plugB) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var helper = Guid.NewGuid();
        var automation = Guid.NewGuid();
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var roomId = await RoomAsync(db);
        db.LogicalDevices.Add(new LogicalDevice(stripDevice, "Outlet", "Strip", null, strip, Moment));
        var deviceA = new LogicalDevice(plugA, "Light", "Plug A", null, sourceA, Moment);
        if (withRoom) deviceA.AssignRoom(roomId, Moment.AddSeconds(1));
        if (criticalKeys) deviceA.SetCriticalCapabilityKeys(["light.isOn"]);
        db.LogicalDevices.Add(deviceA);
        db.LogicalDevices.Add(new LogicalDevice(plugB, "Light", "Plug B", null, sourceB, Moment));
        foreach (var id in new[] { sourceA.Id, sourceB.Id })
            db.DeviceCurrentStates.Add(new DeviceCurrentState(id, null, Moment, Moment, capabilityDescriptorJson: lightModel));
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(plugA, world.PluginInstanceId, JsonDocument.Parse("""{"isExposed":true}"""), Moment));
        db.Helpers.Add(new Helper(helper, HelperType.Boolean, $"flag_{name}", "Flag", "false", "{}", plugB, world.UserId, Moment));
        if (replacedWindows)
        {
            db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), world.UserId, stripDevice, DayOfWeek.Wednesday, new TimeOnly(6, 0), new TimeOnly(22, 0)));
            db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), world.UserId, plugA, DayOfWeek.Tuesday, new TimeOnly(10, 0), new TimeOnly(10, 30)));
        }

        db.Automations.Add(new Automation(automation, $"Auto {name}", null, world.WorkflowId, null, true, false, world.UserId, Moment));
        await db.SaveChangesAsync();
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation, "StateChange",
            JsonSerializer.Serialize(new { deviceId = plugA, canonicalCapabilityKey = "light.isOn", toValue = "true" }), true, Moment));
        await db.SaveChangesAsync();
        return new Rig(name, strip, stripDevice, sourceA, plugA, plugB, automation, helper, roomId);
    }

    private async Task<(Guid Device, Guid Source, Guid Automation)> SeedStripAsync()
    {
        var id = Guid.NewGuid();
        var source = new DeviceSource(world.PluginInstanceId, $"renumber-{id:N}", "Outlet", null, Moment);
        var automation = Guid.NewGuid();
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.LogicalDevices.Add(new LogicalDevice(id, "Outlet", "Renumbered strip", null, source, Moment));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Moment, Moment, capabilityDescriptorJson: Document(Strip(3))));
        db.Automations.Add(new Automation(automation, $"Auto {id:N}", null, world.WorkflowId, null, true, false, world.UserId, Moment));
        await db.SaveChangesAsync();
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation, "StateChange",
            JsonSerializer.Serialize(new { deviceId = id, canonicalCapabilityKey = "outlet.channels[3].isOn", toValue = "true" }), true, Moment));
        await db.SaveChangesAsync();
        return (id, source.Id, automation);
    }

    private async Task<(Guid Device, Guid Source)> SeedRehomedOutletAsync()
    {
        var id = Guid.NewGuid();
        var source = new DeviceSource(world.PluginInstanceId, $"rehome-{id:N}", "Outlet", null, Moment);
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.LogicalDevices.Add(new LogicalDevice(id, "Outlet", "Kitchen plug", null, source, Moment));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Moment, Moment,
            capabilityDescriptorJson: Document(new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
                [new CapabilityAvailability("outlet.state", CapabilityKind.Toggle, true, "State")]))));
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(id, world.PluginInstanceId,
            JsonDocument.Parse("""{"isExposed": true, "matterBridgeName": "Kitchen plug"}"""), Moment));
        db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, $"kettle_{id:N}", "Kettle", "false", "{}", id, world.UserId, Moment));
        await db.SaveChangesAsync();
        return (id, source.Id);
    }

    private async Task<Guid> HelperOfAsync(Guid device) =>
        (Guid)(await world.ScalarAsync($"SELECT \"Id\" FROM automation.helpers WHERE \"AttachedToLogicalDeviceId\" = '{device}'"))!;
}
