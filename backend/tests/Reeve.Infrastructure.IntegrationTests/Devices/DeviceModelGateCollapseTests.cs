using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Locks;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.IntegrationTests.Helpers;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelGateCollapseTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed record Rig(Guid Plugin, Guid User, Guid Room, Guid StripDevice, DeviceSource StripSource, Guid PlugA, DeviceSource SourceA,
        Guid PlugB, DeviceSource SourceB, Guid SceneId, Guid AutomationId, Guid UserDashboard, Guid SharedDashboard, Guid Helper, Guid Reader);

    private static async Task<Rig> SeedAsync(string name, bool mergedPlugA = false, bool stripKnown = false, bool clashingHelper = false, Guid? redescribeJob = null)
    {
        var plugin = Guid.NewGuid();
        var user = Guid.NewGuid();
        var home = Guid.NewGuid();
        var room = Guid.NewGuid();
        var strip = new DeviceSource(plugin, $"strip-{name}", "Outlet", null, Now);
        var sourceA = new DeviceSource(plugin, $"plug-a-{name}", "Light", null, Now);
        var sourceB = new DeviceSource(plugin, $"plug-b-{name}", "Light", null, Now);
        var stripDevice = Guid.NewGuid();
        var plugA = Guid.NewGuid();
        var plugB = Guid.NewGuid();
        var lightModel = JsonSerializer.SerializeToDocument(
            new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]),
            CapabilityDescriptorSerialization.Options);
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        seed.SeedPluginInstance(plugin);
        seed.SeedUser(user);
        seed.SeedHome(home);
        seed.SeedRoom(room, home);
        seed.LogicalDevices.Add(new LogicalDevice(stripDevice, "Outlet", "Strip", null, strip, Now));
        var deviceA = new LogicalDevice(plugA, "Light", "Plug A", null, sourceA, Now);
        deviceA.AssignRoom(room, Now.AddSeconds(1));
        deviceA.SetCriticalCapabilityKeys(["light.isOn", "light.brightness"]);
        if (mergedPlugA) deviceA.AttachSource(new DeviceSource(plugin, $"plug-a-twin-{name}", "Light", null, Now), Now.AddSeconds(2));
        seed.LogicalDevices.Add(deviceA);
        seed.LogicalDevices.Add(new LogicalDevice(plugB, "Light", "Plug B", null, sourceB, Now));
        foreach (var id in new[] { sourceA.Id, sourceB.Id })
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(id, null, Now, Now, capabilityDescriptorJson: lightModel));
        seed.DeviceCloudExposures.Add(new DeviceCloudExposure(plugA, plugin, JsonDocument.Parse("""{"isExposed":true}"""), Now));
        seed.DeviceAccessOverrides.Add(new DeviceAccessOverride(user, plugA, DeviceAccessOverrideMode.ViewOnly, Now));
        seed.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), user, plugB, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(9, 0)));
        var helper = new Helper(Guid.NewGuid(), HelperType.Boolean, $"lamp_flag_{name}", "Lamp flag", "false", "{}", plugB, user, Now);
        seed.Helpers.Add(helper);
        var reader = seed.AddExpressionHelper(user, $"${{device.{plugB:N}.light.isOn}}", Now);
        if (clashingHelper)
        {
            seed.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, helper.Name, "Lamp flag", "false", "{}", plugA, user, Now));
            seed.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, $"strip_flag_{name}", "Strip flag", "false", "{}", stripDevice, user, Now));
        }
        if (stripKnown)
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(strip.Id, null, Now, Now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(StripDescriptor(), CapabilityDescriptorSerialization.Options)));
        if (redescribeJob is { } jobId)
            seed.DeviceModelJobs.Add(new DeviceModelJob(jobId, DeviceModelJobKinds.Redescribe, strip.Id, stripDevice, "{}", Guid.NewGuid(), null, null,
                Now, DateTimeOffset.UtcNow.AddMinutes(2)));
        var userDashboard = new UserDashboard(Guid.NewGuid(), user, "Mine", DashboardJson(plugA, plugB), 0, Now);
        var sharedDashboard = new SharedDashboard(Guid.NewGuid(), $"Shared {name}", DashboardJson(plugB, plugA), false, Now);
        seed.UserDashboards.Add(userDashboard);
        seed.SharedDashboards.Add(sharedDashboard);
        seed.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), plugB, "light.channels", 0, "Lamp socket"));

        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, user, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, plugA, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, plugB, "light.isOn", """{"kind":0,"boolValue":false}""", Now));
        seed.Scenes.Add(scene);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, user, Now, null);
        await seed.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, user, Now, null);
        seed.Automations.Add(automation);
        seed.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId = plugA, canonicalCapabilityKey = "light.isOn", toValue = "true" }), true, Now));
        await seed.SaveChangesAsync();
        return new Rig(plugin, user, room, stripDevice, strip, plugA, sourceA, plugB, sourceB, scene.Id, automation.Id, userDashboard.Id,
            sharedDashboard.Id, helper.Id, reader);
    }

    private static string DashboardJson(Guid first, Guid second) => JsonSerializer.Serialize(new
    {
        version = 1,
        rootContainer = new
        {
            children = new object[]
            {
                new { id = "w1", type = "device", deviceId = first, hiddenCapabilities = new[] { "light.isOn", "light.brightness" } },
                new { id = "w2", type = "historicalChart", series = new[] { new { id = "s1", deviceId = second, metricName = "light.brightness" } } },
            },
        },
    });

    private static CapabilityAvailabilityDescriptor StripDescriptor() => new(DeviceType.Outlet,
    [
        new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(1, "sock-1", "Socket 1"), new ChannelDeclaration(2, "sock-2", "Socket 2")],
        },
    ]);

    private static CollapseRequest Request(Rig rig, string name) => new(rig.Plugin, rig.StripSource.ExternalId,
        [new CollapseReplacement($"plug-a-{name}", null, null, rig.StripSource.ExternalId, 1),
         new CollapseReplacement($"plug-b-{name}", null, null, rig.StripSource.ExternalId, 2)], []);

    private static DeviceModelGate Gate(ReeveDbContext db)
    {
        var signal = Substitute.For<IDeviceModelJobSignal>();
        return GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
    }

    [Fact]
    public async Task Collapsing_a_bridged_plug_into_a_new_strip_raises_the_alert_and_stores_it_on_the_collapse_event()
    {
        var name = $"collapse-exposure-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var announcer = Substitute.For<IDeviceExposureAnnouncer>();
        var signal = Substitute.For<IDeviceModelJobSignal>();

        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Substitute.For<IDeviceRehomeAnnouncer>(), announcer)
            .ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null, CancellationToken.None);

        await announcer.Received(1).AnnounceAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == rig.StripDevice
            && item.EndpointNumbersLost && item.Annotation.WarrantsAlert), Arg.Any<CancellationToken>());
        var stored = ExposureAnnotationJson.Deserialize((await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.Id == result.Collapse!.EventId)).Exposure);
        stored.Entries.Should().NotBeEmpty().And.OnlyContain(entry => entry.Change == ExposureChange.ReIdentified);
    }

    [Fact]
    public async Task Collapsing_unexposed_plugs_into_an_exposed_strip_raises_no_re_add_alert()
    {
        var name = $"collapse-own-exp-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await db.DeviceCloudExposures.ExecuteDeleteAsync();
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(rig.StripDevice, rig.Plugin, JsonDocument.Parse("""{"isExposed":true}"""), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var announcer = Substitute.For<IDeviceExposureAnnouncer>();
        var signal = Substitute.For<IDeviceModelJobSignal>();

        await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Substitute.For<IDeviceRehomeAnnouncer>(), announcer)
            .ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null, CancellationToken.None);

        await announcer.DidNotReceive().AnnounceAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.EndpointNumbersLost), Arg.Any<CancellationToken>());
        await announcer.DidNotReceive().AnnounceAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == rig.PlugA), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_bridged_plug_collapsed_into_a_strip_that_holds_an_unexposed_row_leaves_the_strip_exposed()
    {
        var name = $"collapse-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(rig.StripDevice, rig.Plugin, JsonDocument.Parse("""{"isExposed":false}"""), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await GateWith(db, Substitute.For<IDeviceExposureAnnouncer>())
            .ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null, CancellationToken.None);

        var rows = await db.DeviceCloudExposures.AsNoTracking().ToListAsync();
        rows.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(rig.StripDevice);
        rows[0].MetadataJson!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeTrue();
    }

    private static DeviceModelGate GateWith(ReeveDbContext db, IDeviceExposureAnnouncer announcer, TimeProvider? time = null)
    {
        var signal = Substitute.For<IDeviceModelJobSignal>();
        return GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Substitute.For<IDeviceRehomeAnnouncer>(), announcer, time: time);
    }

    [Fact]
    public async Task A_merged_replaced_plug_that_loses_its_active_source_in_the_collapse_raises_no_re_add_alert()
    {
        var name = $"collapse-mrg-act-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, mergedPlugA: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var announcer = Substitute.For<IDeviceExposureAnnouncer>();

        await GateWith(db, announcer).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        await announcer.DidNotReceive().AnnounceAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.EndpointNumbersLost), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Collapsing_a_bridged_plug_into_an_already_bridged_strip_raises_the_alert_on_the_strip_for_the_accessories_that_vanish()
    {
        var name = $"collapse-own-brg-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, stripKnown: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(rig.StripDevice, rig.Plugin, JsonDocument.Parse("""{"isExposed":true}"""), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var announcer = Substitute.For<IDeviceExposureAnnouncer>();

        var result = await GateWith(db, announcer).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        await announcer.Received(1).AnnounceAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == rig.StripDevice
            && item.EndpointNumbersLost && item.Annotation.WarrantsAlert
            && item.Annotation.Entries.All(entry => entry.Change == ExposureChange.ReIdentified)), Arg.Any<CancellationToken>());
        ExposureAnnotationJson.Deserialize((await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.Id == result.Collapse!.EventId)).Exposure)
            .Entries.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_collapse_stamps_its_events_and_the_retired_rows_from_the_provided_clock()
    {
        var name = $"collapse-clock-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, stripKnown: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var fixedNow = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var gate = GateWith(db, Substitute.For<IDeviceExposureAnnouncer>(), new Microsoft.Extensions.Time.Testing.FakeTimeProvider(fixedNow));

        await gate.ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null, CancellationToken.None);

        var events = await db.DeviceModelEvents.AsNoTracking().ToListAsync();
        events.Should().Contain(item => item.Origin == "collapse").And.Contain(item => item.Origin == "source-removed");
        events.Should().NotBeEmpty().And.OnlyContain(item => item.CreatedAtUtc == fixedNow);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == rig.PlugA)).UpdatedAtUtc.Should().Be(fixedNow);
    }

    [Fact]
    public async Task A_deferred_collapse_announces_the_new_device_with_the_re_add_alert()
    {
        var name = $"collapse-def-exp-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, stripKnown: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var announcer = Substitute.For<IDeviceExposureAnnouncer>();

        var collapsed = await GateWith(db, announcer).ApplyDeferredCollapseAsync(rig.StripSource.Id, Request(rig, name), CancellationToken.None);

        collapsed.Should().NotBeNull();
        await announcer.Received(1).AnnounceAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == rig.StripDevice
            && item.EndpointNumbersLost && item.Annotation.WarrantsAlert), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Collapsing_devices_the_bridge_never_exposed_announces_nothing()
    {
        var name = $"collapse-unexposed-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await db.DeviceCloudExposures.ExecuteDeleteAsync();
        var announcer = Substitute.For<IDeviceExposureAnnouncer>();
        var signal = Substitute.For<IDeviceModelJobSignal>();

        await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Substitute.For<IDeviceRehomeAnnouncer>(), announcer)
            .ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null, CancellationToken.None);

        await announcer.DidNotReceiveWithAnyArgs().AnnounceAsync(default!, default);
    }

    [Fact]
    public async Task Collapse_moves_every_saved_reference_to_the_new_device_and_retires_the_old_ones()
    {
        var name = $"collapse-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        result.Collapse.Should().NotBeNull();
        var actions = await db.SceneDeviceActions.AsNoTracking().Where(action => action.SceneId == rig.SceneId).ToListAsync();
        actions.Should().NotBeEmpty().And.OnlyContain(action => action.LogicalDeviceId == rig.StripDevice);
        actions.Select(action => action.CapabilityKey).Should().BeEquivalentTo("outlet.channels[1].isOn", "outlet.channels[2].isOn");
        var trigger = await db.AutomationTriggers.AsNoTracking().SingleAsync(item => item.AutomationId == rig.AutomationId);
        var config = JsonNode.Parse(trigger.ConfigurationJson)!;
        config["deviceId"]!.GetValue<string>().Should().Be(rig.StripDevice.ToString());
        config["canonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[1].isOn");
        var label = await db.DeviceChannelLabels.AsNoTracking().SingleAsync(item => item.FriendlyName == "Lamp socket");
        (label.LogicalDeviceId, label.CapabilityKey, label.ChannelIndex).Should().Be((rig.StripDevice, "outlet.channels", 2));
        (await db.DeviceCloudExposures.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal(rig.StripDevice);
        (await db.DeviceAccessOverrides.AsNoTracking().SingleAsync(row => row.LogicalDeviceId == rig.StripDevice)).UserId.Should().Be(rig.User);
        var strip = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == rig.StripDevice);
        strip.RoomId.Should().Be(rig.Room);
        JsonSerializer.Deserialize<string[]>(strip.CriticalCapabilityKeysJson!).Should().Equal("outlet.channels[1].isOn");
        (await db.Helpers.AsNoTracking().SingleAsync(item => item.Id == rig.Helper)).AttachedToLogicalDeviceId.Should().Be(rig.StripDevice);
        (await db.DeviceAccessTimeWindows.AsNoTracking().SingleAsync(row => row.UserId == rig.User && row.LogicalDeviceId == rig.StripDevice))
            .DayOfWeek.Should().Be(DayOfWeek.Monday);
        var mine = JsonNode.Parse((await db.UserDashboards.AsNoTracking().SingleAsync(item => item.Id == rig.UserDashboard)).DefinitionJson)!;
        var widget = mine["rootContainer"]!["children"]![0]!;
        widget["deviceId"]!.GetValue<string>().Should().Be(rig.StripDevice.ToString());
        widget["hiddenCapabilities"]!.AsArray().Select(item => item!.GetValue<string>()).Should().Equal("outlet.channels[1].isOn");
        var shared = JsonNode.Parse((await db.SharedDashboards.AsNoTracking().SingleAsync(item => item.Id == rig.SharedDashboard)).DefinitionJson)!;
        shared["rootContainer"]!["children"]![0]!["deviceId"]!.GetValue<string>().Should().Be(rig.StripDevice.ToString());
        shared["rootContainer"]!["children"]![1]!["series"]![0]!["deviceId"]!.GetValue<string>().Should().Be(rig.PlugA.ToString(),
            "a chart keeps plotting the history that stays on the retired device");

        foreach (var oldId in new[] { rig.PlugA, rig.PlugB })
        {
            var old = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == oldId);
            old.IsRetired.Should().BeTrue();
            old.ReplacedByDeviceId.Should().Be(rig.StripDevice);
            (await db.SceneDeviceActions.CountAsync(action => action.LogicalDeviceId == oldId)).Should().Be(0);
            (await db.DeviceModelJobs.CountAsync(job => job.DeviceId == oldId && job.Kind == DeviceModelJobKinds.Revalidate)).Should().Be(1);
        }
        (await db.DeviceSources.AsNoTracking().Select(source => source.Id).ToListAsync())
            .Should().BeEquivalentTo([rig.StripSource.Id], "both replaced sources are gone");
        var model = await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.DeviceId == rig.StripDevice && item.Origin == "collapse");
        model.SourceId.Should().Be(rig.StripSource.Id);
        (await db.DeviceModelJobs.CountAsync(job => job.DeviceId == rig.StripDevice && job.ModelEventId == model.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Collapse_keeps_the_replaced_devices_id_in_a_helper_expression_and_moves_the_attached_helper()
    {
        var name = $"collapse-expression-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        var reading = await db.ReadExpressionAsync(rig.Reader);
        reading.Body.Should().Be($"${{device.{rig.PlugB:N}.light.isOn}}");
        reading.Keys.Should().Equal($"device:{rig.PlugB:N}:light:isOn");
        (await db.Helpers.AsNoTracking().SingleAsync(item => item.Id == rig.Helper)).AttachedToLogicalDeviceId.Should().Be(rig.StripDevice);
    }

    [Fact]
    public async Task A_carried_scene_action_that_collides_with_the_new_devices_own_is_dropped_and_reported()
    {
        var name = $"collapse-scene-clash-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var own = new SceneDeviceAction(Guid.NewGuid(), rig.SceneId, rig.StripDevice, "outlet.channels[1].isOn", """{"kind":0,"boolValue":false}""", Now);
        Guid carried;
        await using (var seed = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            seed.SceneDeviceActions.Add(own);
            await seed.SaveChangesAsync();
            carried = await seed.SceneDeviceActions.AsNoTracking().Where(action => action.LogicalDeviceId == rig.PlugA).Select(action => action.Id).SingleAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        var actions = await db.SceneDeviceActions.AsNoTracking().Where(action => action.SceneId == rig.SceneId).ToListAsync();
        actions.Should().NotBeEmpty().And.OnlyContain(action => action.LogicalDeviceId == rig.StripDevice);
        actions.Single(action => action.CapabilityKey == "outlet.channels[1].isOn").Id.Should().Be(own.Id);
        actions.Select(action => action.CapabilityKey).Should().BeEquivalentTo("outlet.channels[1].isOn", "outlet.channels[2].isOn");
        result.Collapse!.Ignored.Should().ContainSingle(item => item.Contains(carried.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_commit_leaves_every_reference_and_source_where_it_was()
    {
        var name = $"collapse-fail-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);

        await using (var failing = TestDbContextFactory.Create(name, false, false, [new FailCommit()]))
        {
            var act = () => Gate(failing).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
                Request(rig, name), null, CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit refused by the test");
        }

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.SceneDeviceActions.AsNoTracking().Select(action => action.LogicalDeviceId).ToListAsync())
            .Should().BeEquivalentTo([rig.PlugA, rig.PlugB]);
        (await verify.SceneDeviceActions.AsNoTracking().Select(action => action.CapabilityKey).ToListAsync()).Should().NotBeEmpty().And.OnlyContain(key => key == "light.isOn");
        JsonNode.Parse((await verify.AutomationTriggers.AsNoTracking().SingleAsync()).ConfigurationJson)!["deviceId"]!.GetValue<string>()
            .Should().Be(rig.PlugA.ToString());
        (await verify.DeviceSources.AsNoTracking().CountAsync()).Should().Be(3);
        (await verify.LogicalDevices.AsNoTracking().CountAsync(device => device.RetiredAtUtc != null)).Should().Be(0);
        (await verify.DeviceCloudExposures.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal(rig.PlugA);
        (await verify.DeviceModelEvents.CountAsync(item => item.Origin == "collapse")).Should().Be(0);
        (await verify.Helpers.AsNoTracking().SingleAsync(item => item.Id == rig.Helper)).AttachedToLogicalDeviceId.Should().Be(rig.PlugB);
        (await verify.UserDashboards.AsNoTracking().SingleAsync(item => item.Id == rig.UserDashboard)).DefinitionJson
            .Should().Contain(rig.PlugA.ToString()).And.NotContain(rig.StripDevice.ToString());
    }

    [Fact]
    public async Task Repeating_the_report_after_a_collapse_changes_nothing()
    {
        var name = $"collapse-twice-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        var again = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        again.Collapse.Should().BeNull();
        (await db.DeviceModelEvents.CountAsync(item => item.Origin == "collapse")).Should().Be(1);
        (await db.SceneDeviceActions.AsNoTracking().CountAsync(action => action.LogicalDeviceId == rig.StripDevice)).Should().Be(2);
    }

    [Fact]
    public async Task An_old_device_that_keeps_another_source_loses_only_the_replaced_one()
    {
        var name = $"collapse-merged-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, mergedPlugA: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        result.Collapse!.RetiredDeviceIds.Should().BeEquivalentTo([rig.PlugB]);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == rig.PlugA)).IsRetired.Should().BeFalse();
        (await db.SceneDeviceActions.AsNoTracking().CountAsync(action => action.LogicalDeviceId == rig.PlugA)).Should().Be(1,
            "a device that survives keeps its references");
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == rig.PlugA && item.Origin == "source-removed")).Should().Be(1);
        (await db.DeviceCloudExposures.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal([rig.PlugA],
            "a device that stays keeps its exposure and the new device takes none from it");
        (await db.DeviceAccessOverrides.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal([rig.PlugA]);
    }

    [Fact]
    public async Task A_reference_the_collapse_cannot_carry_stays_on_the_retired_device()
    {
        var name = $"collapse-uncarried-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using (var seed = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            seed.SceneDeviceActions.Add(new SceneDeviceAction(Guid.NewGuid(), rig.SceneId, rig.PlugA, "light.brightness", """{"kind":1,"numberValue":10}""", Now));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        (await db.SceneDeviceActions.AsNoTracking().Where(action => action.LogicalDeviceId == rig.PlugA).Select(action => action.CapabilityKey)
            .ToListAsync()).Should().Equal("light.brightness");
        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == rig.PlugA)).IsRetired.Should().BeTrue();
    }

    [Fact]
    public async Task Two_helpers_of_one_name_do_not_abort_the_collapse_and_the_clashing_one_stays_behind()
    {
        var name = $"collapse-helpers-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, clashingHelper: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
            Request(rig, name), null, CancellationToken.None);

        result.Collapse.Should().NotBeNull("one clashing name must not roll back the whole report");
        var helpers = await db.Helpers.AsNoTracking().Where(item => item.Name == $"lamp_flag_{name}").ToListAsync();
        helpers.Should().HaveCount(2);
        helpers.Count(item => item.AttachedToLogicalDeviceId == rig.StripDevice).Should().Be(1);
        new[] { rig.PlugA, rig.PlugB }.Should().Contain(helpers.Single(item => item.AttachedToLogicalDeviceId != rig.StripDevice).AttachedToLogicalDeviceId!.Value);
        (await db.Helpers.AsNoTracking().CountAsync(item => item.Name == $"strip_flag_{name}" && item.AttachedToLogicalDeviceId == rig.StripDevice)).Should().Be(1);
        result.Collapse!.Ignored.Should().Contain(message => message.Contains($"lamp_flag_{name}"));
    }

    [Fact]
    public async Task A_report_that_also_moves_its_source_applies_the_re_home_alone_and_queues_the_collapse_as_a_job()
    {
        var name = $"collapse-rehome-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var switchLike = StripDescriptor() with { DeviceType = DeviceType.Switch };

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, switchLike, Request(rig, name), null,
            CancellationToken.None);

        result.Rehome.Should().NotBeNull();
        result.Collapse.Should().BeNull("the collapse is a separate model change");
        result.CollapseDeferred!.ReplacedSourceIds.Should().BeEquivalentTo(rig.SourceA.ExternalId, rig.SourceB.ExternalId);
        var job = await db.DeviceModelJobs.AsNoTracking().SingleAsync(item => item.Kind == DeviceModelJobKinds.Collapse);
        job.State.Should().Be(DeviceModelJobStates.Queued);
        job.SourceId.Should().Be(rig.StripSource.Id);
        (await db.SceneDeviceActions.AsNoTracking().Select(action => action.LogicalDeviceId).ToListAsync()).Should().BeEquivalentTo([rig.PlugA, rig.PlugB]);
        (await db.DeviceSources.AsNoTracking().CountAsync()).Should().Be(3, "nothing is replaced before the job runs");
        (await db.DeviceModelEvents.CountAsync(item => item.Origin == "collapse")).Should().Be(0);
    }

    [Fact]
    public async Task The_deferred_collapse_runs_against_the_device_the_source_ended_up_on_and_records_its_own_event()
    {
        var name = $"collapse-deferred-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        Guid target;
        await using (var first = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var rehomed = await Gate(first).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery,
                StripDescriptor() with { DeviceType = DeviceType.Switch }, Request(rig, name), null, CancellationToken.None);
            target = rehomed.Rehome!.TargetDeviceId;
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var collapsed = await Gate(db).ApplyDeferredCollapseAsync(rig.StripSource.Id, Request(rig, name), CancellationToken.None);

        collapsed.Should().NotBeNull();
        collapsed!.NewDeviceId.Should().Be(target);
        (await db.SceneDeviceActions.AsNoTracking().Select(action => action.LogicalDeviceId).Distinct().ToListAsync()).Should().Equal(target);
        (await db.DeviceSources.AsNoTracking().CountAsync()).Should().Be(1, "both replaced sources are gone");
        (await db.Helpers.AsNoTracking().SingleAsync(item => item.Id == rig.Helper)).AttachedToLogicalDeviceId.Should().Be(target);
        var events = await db.DeviceModelEvents.AsNoTracking().Where(item => item.DeviceId == target).ToListAsync();
        events.Should().ContainSingle(item => item.Origin == "discovery", "the re-home keeps its own event");
        events.Should().ContainSingle(item => item.Origin == "collapse" && item.Id == collapsed.EventId);
    }

    [Fact]
    public async Task Running_the_deferred_collapse_again_finds_nothing_left_and_records_no_second_event()
    {
        var name = $"collapse-redo-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using (var first = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            await Gate(first).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery,
                StripDescriptor() with { DeviceType = DeviceType.Switch }, Request(rig, name), null, CancellationToken.None);
        await using (var once = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            (await Gate(once).ApplyDeferredCollapseAsync(rig.StripSource.Id, Request(rig, name), CancellationToken.None)).Should().NotBeNull();
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var again = await Gate(db).ApplyDeferredCollapseAsync(rig.StripSource.Id, Request(rig, name), CancellationToken.None);

        again.Should().BeNull();
        (await db.DeviceModelEvents.CountAsync(item => item.Origin == "collapse")).Should().Be(1);
    }

    [Fact]
    public async Task A_deferred_collapse_whose_reporting_source_is_gone_does_nothing()
    {
        var name = $"collapse-gone-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyDeferredCollapseAsync(Guid.NewGuid(), Request(rig, name), CancellationToken.None);

        result.Should().BeNull();
        (await db.DeviceSources.AsNoTracking().CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Carrying_access_does_not_duplicate_an_override_and_keeps_the_new_devices_own_room_and_critical_keys()
    {
        var name = $"collapse-access-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        Guid ownRoom;
        await using (var seed = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            ownRoom = Guid.NewGuid();
            seed.SeedRoom(ownRoom, (await seed.Rooms.AsNoTracking().SingleAsync(item => item.Id == rig.Room)).HomeId);
            var strip = await seed.LogicalDevices.SingleAsync(device => device.Id == rig.StripDevice);
            strip.AssignRoom(ownRoom, Now.AddSeconds(1));
            strip.SetCriticalCapabilityKeys(["outlet.channels[2].isOn"]);
            seed.DeviceAccessOverrides.Add(new DeviceAccessOverride(rig.User, rig.StripDevice, DeviceAccessOverrideMode.ViewOnly, Now));
            seed.DeviceAccessOverrides.Add(new DeviceAccessOverride(rig.User, rig.PlugB, DeviceAccessOverrideMode.Hidden, Now));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        (await db.DeviceAccessOverrides.AsNoTracking().SingleAsync(row => row.LogicalDeviceId == rig.StripDevice && row.UserId == rig.User))
            .Mode.Should().Be(DeviceAccessOverrideMode.Hidden, "the stricter mode wins and no second row appears");
        var stripRow = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == rig.StripDevice);
        stripRow.RoomId.Should().Be(ownRoom);
        JsonSerializer.Deserialize<string[]>(stripRow.CriticalCapabilityKeysJson!).Should().BeEquivalentTo("outlet.channels[1].isOn", "outlet.channels[2].isOn");
    }

    [Fact]
    public async Task A_redescribe_that_collapses_completes_its_job_as_applied_even_when_the_descriptor_did_not_change()
    {
        var name = $"collapse-job-{Guid.NewGuid():N}";
        var jobId = Guid.NewGuid();
        var rig = await SeedAsync(name, stripKnown: true, redescribeJob: jobId);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Rediscover, StripDescriptor(), Request(rig, name), jobId,
            CancellationToken.None);

        var job = await db.DeviceModelJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        job.State.Should().Be(DeviceModelJobStates.Applied);
        job.ModelEventId.Should().Be(result.Collapse!.EventId);
    }

    [Fact]
    public async Task A_report_that_collapses_and_renumbers_leaves_the_strip_references_for_the_scan()
    {
        var name = $"collapse-renumber-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name, stripKnown: true);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        static CapabilityAvailabilityDescriptor WithSpare(int number) => new(DeviceType.Outlet,
        [
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, "sock-1", "Socket 1"), new ChannelDeclaration(2, "sock-2", "Socket 2"),
                    new ChannelDeclaration(number, "sock-9", "Spare")],
            },
        ]);
        await db.DeviceCurrentStates.Where(state => state.DeviceSourceId == rig.StripSource.Id).ExecuteUpdateAsync(update => update.SetProperty(
            state => state.CapabilityDescriptorJson, JsonSerializer.SerializeToDocument(WithSpare(4), CapabilityDescriptorSerialization.Options)));
        var trigger = new AutomationTrigger(Guid.NewGuid(), rig.AutomationId, "StateChange",
            JsonSerializer.Serialize(new { deviceId = rig.StripDevice, canonicalCapabilityKey = "outlet.channels[4].isOn", toValue = "true" }), true, Now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, WithSpare(6), Request(rig, name), null,
            CancellationToken.None);

        result.Collapse.Should().NotBeNull("the report still replaced the two plugs");
        var saved = await db.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == trigger.Id);
        JsonNode.Parse(saved.ConfigurationJson)!["canonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[4].isOn",
            "a collapse takes its own locks, so the renumber is left to the scan's finding");
    }

    [Fact]
    public async Task A_collapse_that_moved_an_exposure_says_so_for_the_bridge_to_rebuild_its_gate()
    {
        var name = $"collapse-exposure-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        result.Collapse!.ExposureMovedFrom.Should().Equal(rig.PlugA);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_new_device_ends_with_only_the_stricter_set_of_windows_a_user_carried_never_a_union(bool plugAIsStricter)
    {
        var name = $"collapse-windows-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using (var seed = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            seed.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), rig.User, rig.StripDevice, DayOfWeek.Wednesday, new TimeOnly(6, 0), new TimeOnly(22, 0)));
            seed.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), rig.User, rig.PlugA, DayOfWeek.Tuesday, new TimeOnly(10, 0),
                plugAIsStricter ? new TimeOnly(10, 30) : new TimeOnly(13, 0)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        var rows = await db.DeviceAccessTimeWindows.AsNoTracking().Where(row => row.UserId == rig.User && row.LogicalDeviceId == rig.StripDevice).ToListAsync();
        rows.Select(row => (row.DayOfWeek, row.StartTime, row.EndTime)).Should().Equal(
            [plugAIsStricter
                ? (DayOfWeek.Tuesday, new TimeOnly(10, 0), new TimeOnly(10, 30))
                : (DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(9, 0))],
            "the strip's own wider windows and the looser carried set are both dropped");
    }

    [Fact]
    public async Task A_new_device_that_already_has_the_strictest_windows_keeps_them_and_takes_none()
    {
        var name = $"collapse-windows-own-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await using (var seed = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            seed.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), rig.User, rig.StripDevice, DayOfWeek.Wednesday, new TimeOnly(9, 0), new TimeOnly(9, 15)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        (await db.DeviceAccessTimeWindows.AsNoTracking().Where(row => row.UserId == rig.User && row.LogicalDeviceId == rig.StripDevice)
            .Select(row => row.DayOfWeek).ToListAsync()).Should().Equal(DayOfWeek.Wednesday);
    }

    [Fact]
    public async Task A_replaced_device_with_no_channel_mapped_is_retired_but_keeps_its_helper_access_and_windows()
    {
        var name = $"collapse-unmapped-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var request = new CollapseRequest(rig.Plugin, rig.StripSource.ExternalId,
            [new CollapseReplacement($"plug-a-{name}", null, null, rig.StripSource.ExternalId, 1)], [$"plug-b-{name}"]);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), request, null,
            CancellationToken.None);

        result.Collapse!.RetiredDeviceIds.Should().BeEquivalentTo([rig.PlugA, rig.PlugB]);
        (await db.Helpers.AsNoTracking().SingleAsync(item => item.Id == rig.Helper)).AttachedToLogicalDeviceId.Should().Be(rig.PlugB,
            "nothing maps plug B onto the strip, so what it owns is not moved");
        (await db.DeviceAccessTimeWindows.AsNoTracking().CountAsync(row => row.LogicalDeviceId == rig.StripDevice)).Should().Be(0);
        (await db.DeviceCloudExposures.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal([rig.StripDevice],
            "plug A is mapped, so its exposure moves");
    }

    [Fact]
    public async Task A_failed_re_home_commit_leaves_no_collapse_job_and_moves_nothing()
    {
        var name = $"collapse-rehome-fail-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);

        await using (var failing = TestDbContextFactory.Create(name, false, false, [new FailCommit()]))
        {
            var act = () => Gate(failing).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery,
                StripDescriptor() with { DeviceType = DeviceType.Switch }, Request(rig, name), null, CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit refused by the test");
        }

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.DeviceModelJobs.CountAsync(job => job.Kind == DeviceModelJobKinds.Collapse)).Should().Be(0,
            "the job row commits with the re-home or not at all");
        (await verify.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(3);
        (await verify.DeviceSources.AsNoTracking().CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task After_a_second_re_home_the_deferred_collapse_lands_on_the_newest_owner()
    {
        var name = $"collapse-rehome-twice-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        Guid first;
        await using (var one = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            first = (await Gate(one).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery,
                StripDescriptor() with { DeviceType = DeviceType.Switch }, Request(rig, name), null, CancellationToken.None)).Rehome!.TargetDeviceId;
        Guid second;
        await using (var two = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            second = (await Gate(two).ApplyAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), CancellationToken.None)).Rehome!.TargetDeviceId;
        second.Should().NotBe(first);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var collapsed = await Gate(db).ApplyDeferredCollapseAsync(rig.StripSource.Id, Request(rig, name), CancellationToken.None);

        collapsed!.NewDeviceId.Should().Be(second);
        (await db.SceneDeviceActions.AsNoTracking().Select(action => action.LogicalDeviceId).Distinct().ToListAsync()).Should().Equal(second);
    }

    private sealed record CriticalSites(Guid BoundAutomation, Guid DisabledAutomation, Guid DraftedWorkflow, Guid PublishedOnlyWorkflow,
        string PublishedDefinition);

    private static string BlocksOn(Guid device, string key) => $$$"""
        {"nodes":[{"id":"set","blockTypeId":"SetDeviceState","position":{"x":0,"y":0},"configuration":{"DeviceId":"{{{device}}}","CanonicalCapabilityKey":"{{{key}}}","Value":true}},
        {"id":"cam","blockTypeId":"SendCameraNotification","position":{"x":0,"y":0},"configuration":{"Device":"{{{device}}}"}},
        {"id":"get","blockTypeId":"GetDeviceBoolProperty","position":{"x":0,"y":0},"configuration":{"Device":"{{{device}}}"}}],"edges":[]}
        """;

    private static string Target(Guid device, string key) => $$"""{"deviceId":"{{device:D}}","key":"{{key}}"}""";

    private static string PropertyLiteralsOn(Guid set, Guid passed) =>
        "{\"nodes\":[{\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},"
        + "{\"id\":\"set\",\"blockTypeId\":\"SetProperty\",\"typeArguments\":{\"T\":\"Boolean\"}},"
        + "{\"id\":\"call\",\"blockTypeId\":\"SubWorkflow\",\"configuration\":{\"WorkflowId\":\"" + Guid.NewGuid() + "\"}}],"
        + "\"edges\":[{\"id\":\"e1\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"set\",\"mappings\":{"
        + "\"Target\":{\"type\":\"literal\",\"literalValue\":" + Target(set, "light.isOn") + "},"
        + "\"Value\":{\"type\":\"literal\",\"literalValue\":true}}},"
        + "{\"id\":\"e2\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"call\",\"mappings\":{"
        + "\"Light\":{\"type\":\"literal\",\"literalValue\":" + Target(passed, "light.isOn") + "}}}]}";

    [Fact]
    public async Task Collapse_moves_the_property_literals_of_a_draft_as_one_value_each()
    {
        var name = $"collapse-prop-lit-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig, draftDefinition: PropertyLiteralsOn(rig.PlugA, rig.PlugB));
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        var drafted = await db.WorkflowStore().Workflows.AsNoTracking().Include(item => item.DraftVersion).SingleAsync(item => item.Id == sites.DraftedWorkflow);
        var edges = JsonNode.Parse(drafted.DraftVersion!.DefinitionJson)!["edges"]!.AsArray();
        JsonNode.DeepEquals(edges[0]!["mappings"]!["Target"]!["literalValue"], JsonNode.Parse(Target(rig.StripDevice, "outlet.channels[1].isOn")))
            .Should().BeTrue();
        edges[0]!["mappings"]!["Value"]!["literalValue"]!.GetValue<bool>().Should().BeTrue();
        JsonNode.DeepEquals(edges[1]!["mappings"]!["Light"]!["literalValue"], JsonNode.Parse(Target(rig.StripDevice, "outlet.channels[2].isOn")))
            .Should().BeTrue();
    }

    private const string DeclaredInputs =
        """[{"name":"lamp","type":"Device"},{"name":"target","type":"Property<Boolean>"},{"name":"note","type":"String"},{"name":"unrelated","type":"String"}]""";

    private static async Task<ReeveWorkflow.Core.Model.Workflow> SeedDraftedAsync(ReeveDbContext seed, Rig rig, string title,
        string? retryPolicy = null, string? draftDefinition = null, Guid? id = null)
    {
        var drafted = SeededWorkflow.New(id ?? Guid.NewGuid(), title, null, SeededWorkflow.WellFormed(BlocksOn(rig.PlugA, "light.isOn")), null, null, true, rig.User, Now, null);
        await seed.SeedWorkflowAsync(drafted);
        if (retryPolicy is not null)
            await seed.WorkflowStore().Workflows.Where(item => item.Id == drafted.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.RetryPolicyJson, retryPolicy));
        var draft = new ReeveWorkflow.Core.Model.WorkflowVersion(Guid.NewGuid(), drafted.Id, 2,
            SeededWorkflow.WellFormed(draftDefinition ?? BlocksOn(rig.PlugA, "light.isOn")), null, null, rig.User, Now);
        seed.WorkflowStore().WorkflowVersions.Add(draft);
        await seed.WorkflowStore().SaveChangesAsync();
        drafted.SetDraftVersion(draft, Now);
        await seed.WorkflowStore().SaveChangesAsync();
        return drafted;
    }

    private static async Task<CriticalSites> SeedCriticalSitesAsync(string name, Rig rig, string? draftRetryPolicy = null, string? draftDefinition = null)
    {
        await using var seed = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var published = SeededWorkflow.WellFormed(BlocksOn(rig.PlugA, "light.isOn"));
        var drafted = await SeedDraftedAsync(seed, rig, "Drafted", draftRetryPolicy, draftDefinition);
        var publishedOnly = SeededWorkflow.New(Guid.NewGuid(), "Published only", null, published, DeclaredInputs, null, true, rig.User, Now, null);
        await seed.SeedWorkflowAsync(publishedOnly);

        var bound = new Automation(Guid.NewGuid(), "Bound", null, publishedOnly.Id,
            JsonSerializer.Serialize(new { lamp = rig.PlugA, target = new { deviceId = rig.PlugB.ToString("D"), key = "light.isOn" }, note = $"{rig.PlugB}:light.isOn",
                unrelated = "hello" }), true, false, rig.User, Now, null);
        var disabled = new Automation(Guid.NewGuid(), "Disabled by the model", null, publishedOnly.Id, JsonSerializer.Serialize(new { target = new { deviceId = rig.PlugA.ToString("D"), key = "light.isOn" } }), true, false,
            rig.User, Now, null);
        seed.Automations.AddRange(bound, disabled);
        seed.AutomationHolds.Add(new AutomationHold(disabled.Id, AutomationDisabledReasons.DeviceModel, null, Now.AddMinutes(1)));
        await seed.SaveChangesAsync();
        return new CriticalSites(bound.Id, disabled.Id, drafted.Id, publishedOnly.Id, published);
    }

    [Fact]
    public async Task Collapse_moves_property_bindings_and_leaves_the_hold_of_a_held_automation_alone()
    {
        var name = $"collapse-bindings-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        var bound = JsonNode.Parse((await db.Automations.AsNoTracking().SingleAsync(item => item.Id == sites.BoundAutomation)).InputParametersJson!)!;
        bound["lamp"]!.GetValue<string>().Should().Be(rig.PlugA.ToString(), "a bare device binding is used with a key the collapse does not move");
        bound["target"]!.ToJsonString().Should().Be(Target(rig.StripDevice, "outlet.channels[2].isOn"));
        bound["note"]!.GetValue<string>().Should().Be($"{rig.PlugB}:light.isOn", "a text parameter is not a device reference");
        bound["unrelated"]!.GetValue<string>().Should().Be("hello");
        var disabled = await db.StoredAutomationAsync(sites.DisabledAutomation);
        disabled.InputParametersJson.Should().Contain(Target(rig.StripDevice, "outlet.channels[1].isOn")).And.NotContain(rig.PlugA.ToString());
        disabled.IsEnabled.Should().BeTrue();
        disabled.HeldFor().Should().Equal(AutomationDisabledReasons.DeviceModel);
    }

    [Fact]
    public async Task Collapse_rewrites_a_workflow_draft_and_leaves_the_published_version_and_draftless_workflows_alone()
    {
        var name = $"collapse-drafts-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        var store = db.WorkflowStore();
        var drafted = await store.Workflows.AsNoTracking().Include(item => item.DraftVersion).Include(item => item.CurrentVersion)
            .SingleAsync(item => item.Id == sites.DraftedWorkflow);
        var draft = JsonNode.Parse(drafted.DraftVersion!.DefinitionJson)!["nodes"]!.AsArray();
        draft[0]!["configuration"]!["DeviceId"]!.GetValue<string>().Should().Be(rig.StripDevice.ToString());
        draft[0]!["configuration"]!["CanonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[1].isOn");
        draft[1]!["configuration"]!["Device"]!.GetValue<string>().Should().Be(rig.StripDevice.ToString());
        draft[2]!["configuration"]!["Device"]!.GetValue<string>().Should().Be(rig.PlugA.ToString(), "a keyed block with no literal key does not move without its key");
        drafted.CurrentVersion!.DefinitionJson.Should().Contain(rig.PlugA.ToString().ToLowerInvariant()).And.NotContain(rig.StripDevice.ToString());
        (await store.WorkflowVersions.AsNoTracking().CountAsync(item => item.WorkflowId == sites.DraftedWorkflow)).Should().Be(2);
        var untouched = await store.Workflows.AsNoTracking().Include(item => item.CurrentVersion).SingleAsync(item => item.Id == sites.PublishedOnlyWorkflow);
        untouched.DraftVersionId.Should().BeNull("a workflow with no draft gets none");
        untouched.CurrentVersion!.DefinitionJson.Should().NotContain(rig.StripDevice.ToString());
    }

    [Fact]
    public async Task A_failed_commit_leaves_bindings_and_drafts_where_they_were()
    {
        var name = $"collapse-crit-fail-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);

        await using (var failing = TestDbContextFactory.Create(name, false, false, [new FailCommit()]))
        {
            var act = () => Gate(failing).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(),
                Request(rig, name), null, CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit refused by the test");
        }

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.Automations.AsNoTracking().Where(item => item.Id == sites.BoundAutomation || item.Id == sites.DisabledAutomation)
            .Select(item => item.InputParametersJson).ToListAsync()).Should().NotBeEmpty().And.OnlyContain(json => json!.Contains(rig.PlugA.ToString()) && !json.Contains(rig.StripDevice.ToString()));
        var draft = await verify.WorkflowStore().Workflows.AsNoTracking().Include(item => item.DraftVersion).SingleAsync(item => item.Id == sites.DraftedWorkflow);
        draft.DraftVersion!.DefinitionJson.Should().Contain(rig.PlugA.ToString()).And.NotContain(rig.StripDevice.ToString());
    }

    [Fact]
    public async Task A_draft_the_editor_refuses_is_left_as_it_is_and_reported_while_the_rest_of_the_collapse_commits()
    {
        var name = $"collapse-refused-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig, draftRetryPolicy: "not json");
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        result.Collapse!.Ignored.Should().Contain(message => message.Contains(sites.DraftedWorkflow.ToString()) && message.Contains("not rewritten"));
        var draft = await db.WorkflowStore().Workflows.AsNoTracking().Include(item => item.DraftVersion).SingleAsync(item => item.Id == sites.DraftedWorkflow);
        draft.DraftVersion!.DefinitionJson.Should().Contain(rig.PlugA.ToString()).And.NotContain(rig.StripDevice.ToString());
        (await db.Automations.AsNoTracking().SingleAsync(item => item.Id == sites.BoundAutomation)).InputParametersJson.Should().Contain(Target(rig.StripDevice, "outlet.channels[2].isOn"));
        (await db.DeviceSources.AsNoTracking().AnyAsync(item => item.Id == rig.SourceA.Id)).Should().BeFalse("the replaced source is still removed");
    }

    [Fact]
    public async Task A_draft_that_does_not_read_is_skipped_and_reported_instead_of_failing_every_retry_of_the_collapse()
    {
        var name = $"collapse-unreadable-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var unreadable = $$$"""
            {"nodes":[{"id":"get","blockTypeId":"GetDeviceBoolProperty","position":{"x":0,"y":0},"configuration":{"Device":"{{{rig.PlugA}}}","CanonicalCapabilityKey":"light.isOn"}}],
            "edges":[{"id":"e","sourceNodeId":null,"targetNodeId":"get"}]}
            """;
        var sites = await SeedCriticalSitesAsync(name, rig, draftDefinition: unreadable);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var result = await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);

        result.Collapse!.Ignored.Should().Contain(message => message.Contains(sites.DraftedWorkflow.ToString()) && message.Contains("does not read"));
        var draft = await db.WorkflowStore().Workflows.AsNoTracking().Include(item => item.DraftVersion).SingleAsync(item => item.Id == sites.DraftedWorkflow);
        draft.DraftVersion!.DefinitionJson.Should().Contain(rig.PlugA.ToString()).And.NotContain(rig.StripDevice.ToString());
        (await db.Automations.AsNoTracking().SingleAsync(item => item.Id == sites.BoundAutomation)).InputParametersJson.Should().Contain(Target(rig.StripDevice, "outlet.channels[2].isOn"));
        (await db.DeviceSources.AsNoTracking().AnyAsync(item => item.Id == rig.SourceA.Id)).Should().BeFalse();
    }

    private static DeviceModelFinding FindingOn(Guid device, Guid automation) =>
        new(Guid.NewGuid(), device, "automation", automation, "input:lamp", "device.replaced", "replaced", FindingSeverity.Error, null, Now);

    [Fact]
    public async Task A_scan_that_holds_the_revalidation_lock_and_inserts_a_finding_does_not_deadlock_with_the_collapse()
    {
        var name = $"collapse-scan-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        await using var scan = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await using var scanTransaction = await scan.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireAsync(scan, [rig.PlugA], CancellationToken.None);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await WaitUntilSomeoneWaitsOnALockAsync(connectionString);
        scan.DeviceModelFindings.Add(FindingOn(rig.PlugA, sites.BoundAutomation));
        await scan.SaveChangesAsync().WaitAsync(Bound);
        await scanTransaction.CommitAsync();
        await collapse.WaitAsync(Bound);

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.DeviceModelFindings.AsNoTracking().AnyAsync(item => item.DeviceId == rig.PlugA)).Should().BeTrue();
        (await verify.DeviceSources.AsNoTracking().AnyAsync(item => item.Id == rig.SourceA.Id)).Should().BeFalse("the collapse went through");
    }

    [Fact]
    public async Task The_rekey_holds_no_device_row_while_it_waits_for_the_revalidation_lock()
    {
        var name = $"collapse-dev-order-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        await using var holder = new Npgsql.NpgsqlConnection(connectionString);
        await holder.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await HoldAsync(holder, hold, db, Held.RevalidationAdvisory, rig, sites);

        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await WaitUntilSomeoneWaitsOnALockAsync(connectionString);

        await using var probe = new Npgsql.NpgsqlConnection(connectionString);
        await probe.OpenAsync();
        await using var tryLock = new Npgsql.NpgsqlCommand($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = '{rig.PlugA}' FOR UPDATE NOWAIT", probe);
        (await tryLock.ExecuteScalarAsync()).Should().NotBeNull("the device rows lock after the advisory locks, as the scan takes them");
        await hold.CommitAsync();
        await collapse.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_finding_insert_does_not_wait_on_the_device_rows_the_rekey_holds()
    {
        var name = $"collapse-keyshare-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        await using var holder = new Npgsql.NpgsqlConnection(connectionString);
        await holder.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await HoldAsync(holder, hold, db, Held.WorkflowRow, rig, sites);

        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await WaitUntilSomeoneWaitsOnALockAsync(connectionString);

        await using (var other = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        await using (var insert = await other.Database.BeginTransactionAsync())
        {
            await other.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'");
            other.DeviceModelFindings.Add(FindingOn(rig.PlugA, sites.BoundAutomation));
            await other.SaveChangesAsync();
            await insert.CommitAsync();
        }
        await hold.CommitAsync();
        await collapse.WaitAsync(Bound);
    }

    [Fact]
    public async Task The_helpers_of_all_replaced_plugs_are_locked_in_the_order_of_their_ids()
    {
        var name = $"collapse-helper-order-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var (firstPlug, secondPlug) = rig.PlugA.CompareTo(rig.PlugB) < 0 ? (rig.PlugA, rig.PlugB) : (rig.PlugB, rig.PlugA);
        var (lower, higher) = (Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("ffffffff-ffff-ffff-ffff-fffffffffffe"));
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var user = await db.Helpers.AsNoTracking().Where(helper => helper.Id == rig.Helper).Select(helper => helper.CreatedByUserId).SingleAsync();
        db.Helpers.Add(new Helper(higher, HelperType.Boolean, "first_plug_flag", "First plug flag", "false", "{}", firstPlug, user, Now));
        db.Helpers.Add(new Helper(lower, HelperType.Boolean, "second_plug_flag", "Second plug flag", "false", "{}", secondPlug, user, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await using var holder = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await using var hold = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync($"SELECT 1 FROM automation.helpers WHERE \"Id\" = {lower} FOR NO KEY UPDATE");

        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await WaitUntilSomeoneWaitsOnALockAsync(connectionString);

        await holder.ArrangeByHandAsync(() => holder.Database.ExecuteSqlAsync($"UPDATE automation.helpers SET \"DisplayName\" = 'Held' WHERE \"Id\" = {higher}")).WaitAsync(Bound);
        await hold.CommitAsync();
        await collapse.WaitAsync(Bound);

        (await holder.Helpers.AsNoTracking().Where(helper => helper.Id == higher || helper.Id == lower)
            .Select(helper => helper.AttachedToLogicalDeviceId).ToListAsync()).Should().Equal(rig.StripDevice, rig.StripDevice);
    }

    public enum Held { AutomationRow, WorkflowRow, WorkflowAdvisory, RevalidationAdvisory }

    private static async Task WaitUntilSomeoneWaitsOnALockAsync(string connectionString)
    {
        using var timeout = new CancellationTokenSource(Bound);
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync(timeout.Token);
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        while ((long)(await command.ExecuteScalarAsync(timeout.Token))! == 0) await Task.Delay(25, timeout.Token);
    }

    private static string WorkflowTable(ReeveDbContext model)
    {
        var workflows = model.WorkflowStore().Model.FindEntityType(typeof(ReeveWorkflow.Core.Model.Workflow))!;
        return workflows.GetSchema() is { } schema ? $"\"{schema}\".\"{workflows.GetTableName()}\"" : $"\"{workflows.GetTableName()}\"";
    }

    private static async Task HoldAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, ReeveDbContext model, Held held,
        Rig rig, CriticalSites sites)
    {
        var workflows = model.WorkflowStore().Model.FindEntityType(typeof(ReeveWorkflow.Core.Model.Workflow))!;
        var workflowTable = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(workflows.GetTableName()!, workflows.GetSchema());
        var workflowId = workflows.FindProperty(nameof(ReeveWorkflow.Core.Model.Workflow.Id))!.GetColumnName(workflowTable);
        var qualified = WorkflowTable(model);
        var sql = held switch
        {
            Held.AutomationRow => $"SELECT 1 FROM automation.automations WHERE \"Id\" = '{sites.BoundAutomation}' FOR UPDATE",
            Held.WorkflowRow => $"SELECT 1 FROM {qualified} WHERE \"{workflowId}\" = '{sites.DraftedWorkflow}' FOR UPDATE",
            Held.WorkflowAdvisory => $"SELECT pg_advisory_xact_lock(hashtextextended('device-model-workflow:{sites.DraftedWorkflow:D}', 0))",
            _ => $"SELECT pg_advisory_xact_lock(hashtextextended('device-model-revalidation:{rig.PlugA:D}', 0))",
        };
        await using var command = new Npgsql.NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData(Held.AutomationRow)]
    [InlineData(Held.WorkflowRow)]
    [InlineData(Held.WorkflowAdvisory)]
    [InlineData(Held.RevalidationAdvisory)]
    public async Task The_rekey_waits_for_every_lock_the_scan_and_the_operator_writes_take(Held held)
    {
        var name = $"collapse-lock-{(int)held}-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        await using var holder = new Npgsql.NpgsqlConnection(connectionString);
        await holder.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await HoldAsync(holder, hold, db, held, rig, sites);

        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await WaitUntilSomeoneWaitsOnALockAsync(connectionString);
        collapse.IsCompleted.Should().BeFalse("the lock is held by someone else");
        await hold.CommitAsync();
        await collapse.WaitAsync(Bound);

        (await db.Automations.AsNoTracking().SingleAsync(item => item.Id == sites.BoundAutomation)).InputParametersJson.Should().Contain(rig.StripDevice.ToString());
    }

    [Fact]
    public async Task The_rekey_holds_the_automation_rows_while_it_waits_for_a_workflow_row()
    {
        var name = $"collapse-order-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        await using var holder = new Npgsql.NpgsqlConnection(connectionString);
        await holder.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await HoldAsync(holder, hold, db, Held.WorkflowRow, rig, sites);

        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await WaitUntilSomeoneWaitsOnALockAsync(connectionString);

        await using var probe = new Npgsql.NpgsqlConnection(connectionString);
        await probe.OpenAsync();
        await using var tryLock = new Npgsql.NpgsqlCommand($"SELECT 1 FROM automation.automations WHERE \"Id\" = '{sites.BoundAutomation}' FOR UPDATE NOWAIT", probe);
        var attempt = async () => await tryLock.ExecuteScalarAsync();
        var taken = await attempt.Should().ThrowAsync<Npgsql.PostgresException>();
        taken.Which.SqlState.Should().Be("55P03", "automation rows lock before workflow rows, as every other writer takes them");
        await hold.CommitAsync();
        await collapse.WaitAsync(Bound);
    }

    private static bool LocksAutomationRows(DbCommand command) =>
        command.CommandText.Contains("FROM automation.automations", StringComparison.Ordinal) && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal);

    [Fact]
    public async Task An_automation_that_gains_a_reference_while_the_rekey_is_locking_is_reported_and_not_rewritten()
    {
        var name = $"collapse-late-auto-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var park = new ParkOnCommand(LocksAutomationRows);
        await using var db = TestDbContextFactory.Create(name, false, false, [park]);
        var collapse = Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None);
        await park.Parked.WaitAsync(Bound);
        Guid late;
        await using (var other = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var added = new Automation(Guid.NewGuid(), "Late", null, sites.PublishedOnlyWorkflow, $$"""{"target":"{{rig.PlugA}}:light.isOn"}""", true, false, rig.User, Now, null);
            other.Automations.Add(added);
            await other.SaveChangesAsync();
            late = added.Id;
        }
        park.Release();
        var result = await collapse.WaitAsync(Bound);

        result.Collapse!.Ignored.Should().Contain(message => message.Contains(late.ToString()));
        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var json = (await verify.Automations.AsNoTracking().SingleAsync(item => item.Id == late)).InputParametersJson;
        json.Should().Contain(rig.PlugA.ToString()).And.NotContain(rig.StripDevice.ToString(), "its row was not locked, so it was not written");
        (await verify.Automations.AsNoTracking().SingleAsync(item => item.Id == sites.BoundAutomation)).InputParametersJson.Should().Contain(rig.StripDevice.ToString());
    }

    [Fact]
    public async Task A_draft_that_gains_a_reference_while_the_rekey_is_locking_is_reported_and_not_rewritten()
    {
        var name = $"collapse-late-draft-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        var sites = await SeedCriticalSitesAsync(name, rig);
        var workflowLock = DeviceModelAdvisoryLocks.WorkflowKey(sites.DraftedWorkflow);
        using var park = new AdvisoryLockWatch(key => key.Equals(workflowLock));
        await using var db = TestDbContextFactory.Create(name, false, false, []);
        var collapse = park.RunAsync(() => Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null,
            CancellationToken.None));
        await park.Parked.WaitAsync(Bound);
        Guid late;
        await using (var other = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            late = (await SeedDraftedAsync(other, rig, "Late")).Id;
        park.Release();
        var result = await collapse.WaitAsync(Bound);

        result.Collapse!.Ignored.Should().Contain(message => message.Contains(late.ToString()));
        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var drafts = await verify.WorkflowStore().Workflows.AsNoTracking().Include(item => item.DraftVersion).Where(item => item.Id == late || item.Id == sites.DraftedWorkflow)
            .ToDictionaryAsync(item => item.Id, item => item.DraftVersion!.DefinitionJson);
        drafts[late].Should().Contain(rig.PlugA.ToString()).And.NotContain(rig.StripDevice.ToString());
        drafts[sites.DraftedWorkflow].Should().Contain(rig.StripDevice.ToString());
    }

    [Fact]
    public async Task The_rekey_locks_workflow_rows_in_ascending_id_order()
    {
        var name = $"collapse-wf-order-{Guid.NewGuid():N}";
        var rig = await SeedAsync(name);
        await SeedCriticalSitesAsync(name, rig);
        await using (var more = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            foreach (var id in new[] { "f0000000", "80000000", "10000000" })
                await SeedDraftedAsync(more, rig, $"Drafted {id}", id: Guid.Parse($"{id}-0000-0000-0000-000000000001"));
        await using var tableSource = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var table = WorkflowTable(tableSource);
        var locks = new RecordCommands(command => command.CommandText.Contains(table, StringComparison.Ordinal)
            && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal));
        await using var db = TestDbContextFactory.Create(name, false, false, [locks]);

        await Gate(db).ApplyCollapsingAsync(rig.StripSource.Id, ModelChangeOrigin.Discovery, StripDescriptor(), Request(rig, name), null, CancellationToken.None);

        locks.Ids.Should().HaveCountGreaterThanOrEqualTo(4).And.BeInAscendingOrder();
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private sealed class RecordCommands(Func<DbCommand, bool> matches) : DbCommandInterceptor
    {
        private readonly List<Guid> ids = [];

        public IReadOnlyList<Guid> Ids => ids;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (matches(command) && command.Parameters.Count > 0 && command.Parameters[0].Value is Guid id) ids.Add(id);
            return new(result);
        }
    }

    private sealed class ParkOnCommand(Func<DbCommand, bool> matches) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int seen;

        public Task Parked => parked.Task;

        public void Release() => released.TrySetResult();

        private async Task ParkAsync(DbCommand command)
        {
            if (!matches(command) || Interlocked.Increment(ref seen) != 1) return;
            parked.TrySetResult();
            await released.Task.WaitAsync(Bound);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await ParkAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await ParkAsync(command);
            return result;
        }
    }

    private sealed class FailCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("commit refused by the test");
    }
}
