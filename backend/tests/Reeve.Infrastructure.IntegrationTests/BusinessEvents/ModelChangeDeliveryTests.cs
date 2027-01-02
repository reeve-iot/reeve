using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class ModelChangeDeliveryTests : IAsyncLifetime
{
    private const string Brightness = "light.brightness";
    private static readonly DateTimeOffset Earlier = DeviceRemovedWorld.Now.AddHours(-1);

    private DeviceRemovedWorld world = null!;
    private Guid userId;

    private sealed record Lamp(Guid DeviceId, Guid SourceId);

    private sealed record Users(Guid Automation, Guid Caller, Guid Workflow, Guid Scene, Guid Meter, Guid Profile);

    public async ValueTask InitializeAsync()
    {
        world = await DeviceRemovedWorld.StartAsync();
        userId = Guid.NewGuid();
        await using var db = world.Open();
        db.SeedUser(userId);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_retiring_change_reaches_every_object_that_uses_the_device_and_no_other()
    {
        var lamp = await AddLampAsync(Brightness);
        var other = await AddLampAsync(Brightness);
        var users = await AddUsersAsync(lamp.DeviceId);
        var untouched = await AddUsersAsync(other.DeviceId);

        await ReportAsync(lamp, DeviceType.Switch, "switch.state");
        await world.AllDeliveredAsync();

        var findings = await OpenFindingsAsync(lamp.DeviceId);
        findings.Select(finding => (finding.ObjectType, finding.ObjectId)).Distinct().Should().BeEquivalentTo(
            [("automation", users.Automation), ("workflow", users.Workflow), ("scene", users.Scene),
                ("utility-meter", users.Meter), ("babymonitor", users.Profile)]);
        findings.Should().OnlyContain(finding => finding.Code == "device.replaced");
        (await HoldsOfAsync(users.Automation)).Should().ContainSingle();
        (await HoldsOfAsync(users.Caller)).Should().ContainSingle("the caller runs the workflow that uses the device");
        (await OpenFindingsAsync(other.DeviceId)).Should().BeEmpty();
        (await HoldsOfAsync(untouched.Automation)).Should().BeEmpty();
        (await UpdatedAtAsync(untouched.Automation)).Should().Be(Earlier);
    }

    [Fact]
    public async Task A_model_change_waits_for_a_save_that_settled_against_the_old_model_and_then_marks_its_object()
    {
        var lamp = await AddLampAsync(Brightness);
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var findings = new ObjectFindings(db, scope.ServiceProvider.GetRequiredService<IBusinessEvents>());
        await using var save = await db.Database.BeginTransactionAsync();
        await findings.LockAsync(CancellationToken.None);
        var scene = Scene(lamp.DeviceId, Brightness);
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        await findings.SettleAsync([new FindingObject("scene", scene.Id)],
            await new SceneActionReferenceSource(db).ReadForObjectsAsync([scene.Id], CancellationToken.None), DeviceRemovedWorld.Now,
            CancellationToken.None);

        var report = ReportAsync(lamp, DeviceType.Light, "light.isOn");
        await Spin.UntilAsync(async () => report.IsCompleted || await AnyWaitsForAnAdvisoryLockAsync(), TimeSpan.FromMinutes(1));
        report.IsCompleted.Should().BeFalse("the change of the model waits for the save");
        await save.CommitAsync();
        await report;
        await world.AllDeliveredAsync();

        (await OpenFindingsAsync(lamp.DeviceId)).Should().ContainSingle(finding => finding.ObjectType == "scene" && finding.ObjectId == scene.Id);
    }

    private async Task<bool> AnyWaitsForAnAdvisoryLockAsync()
    {
        await using var db = world.Open();
        return await db.Database.SqlQuery<int>(
            $"""
            SELECT count(*)::int AS "Value" FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            """).SingleAsync() > 0;
    }

    [Fact]
    public async Task A_change_delivered_twice_ends_in_the_same_findings_and_holds()
    {
        var lamp = await AddLampAsync(Brightness);
        var users = await AddUsersAsync(lamp.DeviceId);
        await StoreDescriptorAsync(lamp, DeviceType.Light, "light.isOn");
        var change = new DeviceModelChanged(lamp.DeviceId, new ModelChangeCause.Settle());

        await RaiseAsync(change);
        await world.AllDeliveredAsync();
        var first = await SnapshotAsync(lamp.DeviceId);
        var held = await UpdatedAtAsync(users.Automation);
        await RaiseAsync(change);
        await world.AllDeliveredAsync();

        first.Should().NotBeEmpty();
        (await SnapshotAsync(lamp.DeviceId)).Should().Equal(first);
        (await HoldsOfAsync(users.Automation)).Should().ContainSingle();
        (await UpdatedAtAsync(users.Automation)).Should().Be(held);
    }

    [Fact]
    public async Task A_follower_that_fails_does_not_hold_the_other_domains_back()
    {
        var lamp = await AddLampAsync(Brightness);
        var users = await AddUsersAsync(lamp.DeviceId);
        await StoreDescriptorAsync(lamp, DeviceType.Light, "light.isOn");
        world.Faults.FailReadsOf("scene_device_actions");

        await RaiseAsync(new DeviceModelChanged(lamp.DeviceId, new ModelChangeCause.Settle()));
        await Spin.UntilAsync(
            async () => (await OpenFindingsAsync(lamp.DeviceId)).Select(finding => finding.ObjectType).Distinct().Order()
                .SequenceEqual(["automation", "workflow"]),
            TimeSpan.FromMinutes(1));

        (await OpenFindingsAsync(lamp.DeviceId)).Should().NotContain(finding => finding.ObjectType == "scene");
        (await HoldsOfAsync(users.Automation)).Should().ContainSingle();
        (await world.WaitingEventsAsync()).Should().BeGreaterThan(0);

        world.Faults.FailReadsOf(null);
        await world.AllDeliveredAsync();

        (await OpenFindingsAsync(lamp.DeviceId)).Should().Contain(finding => finding.ObjectType == "scene" && finding.ObjectId == users.Scene);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_old_renumbering_delivered_in_any_order_names_the_present_channel(bool newerFirst)
    {
        var lamp = await AddStripAsync(0, 3);
        var scene = await AddSceneAsync(lamp.DeviceId, "outlet.channels[1].isOn");
        var older = await AddRenumberingAsync(lamp, Earlier, from: 1, to: 2);
        var newer = await AddRenumberingAsync(lamp, Earlier.AddMinutes(1), from: 2, to: 3);
        Guid[] order = newerFirst ? [newer, older] : [older, newer];

        foreach (var eventId in order)
        {
            await RaiseAsync(new DeviceModelChanged(lamp.DeviceId, new ModelChangeCause.Structural(eventId)));
            await world.AllDeliveredAsync();
        }

        var finding = (await OpenFindingsAsync(lamp.DeviceId)).Should().ContainSingle().Which;
        finding.ObjectId.Should().Be(scene);
        finding.Code.Should().Be("device.channel.renumbered");
        finding.Message.Should().Contain("3");
    }

    [Fact]
    public async Task A_passthrough_change_judges_only_the_references_to_its_keys()
    {
        var lamp = await AddLampAsync(Brightness);
        await AddUsersAsync(lamp.DeviceId);
        await StoreDescriptorAsync(lamp, DeviceType.Light, "light.isOn");

        await RaiseAsync(new DeviceModelChanged(lamp.DeviceId, new ModelChangeCause.Passthrough(["light.isOn"])));
        await world.AllDeliveredAsync();

        (await OpenFindingsAsync(lamp.DeviceId)).Should().BeEmpty();

        await RaiseAsync(new DeviceModelChanged(lamp.DeviceId, new ModelChangeCause.Passthrough([Brightness])));
        await world.AllDeliveredAsync();

        (await OpenFindingsAsync(lamp.DeviceId)).Should().NotBeEmpty()
            .And.OnlyContain(finding => finding.Severity == FindingSeverity.Warning);
    }

    [Fact]
    public async Task A_report_that_drops_a_labelled_channel_marks_the_label_in_the_same_commit()
    {
        var lamp = await AddStripAsync(0, 1);
        await using (var seed = world.Open())
        {
            seed.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), lamp.DeviceId, "outlet.channels", 1, "Porch"));
            await seed.SaveChangesAsync();
        }

        await ReportAsync(lamp, Strip(0));

        (await OpenFindingsAsync(lamp.DeviceId)).Should().ContainSingle(finding =>
            finding.ObjectType == "device" && finding.Code == "device.channel.labels-orphaned");
        await world.AllDeliveredAsync();
    }

    private static CapabilityAvailabilityDescriptor Strip(params int[] channels) => new(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Outlets")
        {
            Channels = [.. channels.Select(number => new ChannelDeclaration(number, $"c{number}", $"Outlet {number}", Controllable: true))],
        }]);

    private static CapabilityAvailabilityDescriptor Descriptor(DeviceType type, params string[] keys) => new(type,
        [.. keys.Select(key => new CapabilityAvailability(key,
            key == Brightness ? CapabilityKind.Number : CapabilityKind.Toggle, true, key))]);

    private Task<Lamp> AddLampAsync(params string[] extra) =>
        AddDeviceAsync("Light", Descriptor(DeviceType.Light, ["light.isOn", .. extra, "sensor.energy"]));

    private Task<Lamp> AddStripAsync(params int[] channels) => AddDeviceAsync("Outlet", Strip(channels));

    private async Task<Lamp> AddDeviceAsync(string type, CapabilityAvailabilityDescriptor descriptor)
    {
        await using var db = world.Open();
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, Guid.NewGuid().ToString("N"), type, "1.0.0", Earlier);
        var device = new LogicalDevice(Guid.NewGuid(), type, "Lamp", null, source, Earlier);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Earlier, Earlier,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        return new Lamp(device.Id, source.Id);
    }

    private async Task StoreDescriptorAsync(Lamp lamp, DeviceType type, params string[] keys)
    {
        await using var db = world.Open();
        var state = await db.DeviceCurrentStates.SingleAsync(item => item.DeviceSourceId == lamp.SourceId);
        state.UpdateCapabilityDescriptor(JsonSerializer.SerializeToDocument(Descriptor(type, keys),
            CapabilityDescriptorSerialization.Options), Earlier);
        await db.SaveChangesAsync();
    }

    private async Task<Users> AddUsersAsync(Guid device)
    {
        var scene = await AddSceneAsync(device, Brightness);
        await using var db = world.Open();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Dim", null, Dimming(device), null, null, true, userId, Earlier);
        var caller = SeededWorkflow.New(Guid.NewGuid(), "Evening", null, Calling(workflow.Id), null, null, true, userId, Earlier);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWorkflowAsync(caller);
        var direct = new Automation(Guid.NewGuid(), "Hall light", null, workflow.Id, null, true, false, userId, Earlier);
        var through = new Automation(Guid.NewGuid(), "Porch light", null, caller.Id, null, true, false, userId, Earlier);
        db.Automations.AddRange(direct, through);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), direct.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId = device, canonicalCapabilityKey = Brightness }), true, Earlier));
        var meter = new UtilityMeter(Guid.NewGuid(), "Lamp power", UtilityType.Electricity, device, "sensor.energy", "watt_hour",
            MeasurementKind.CumulativeCounter, null, null, true, null, Earlier);
        db.UtilityMeters.Add(meter);
        var profile = new BabyMonitorProfile(Guid.NewGuid(), userId, Earlier);
        profile.Configure(new BabyMonitorProfileSettings($"Nursery {device:N}", device, ["cry"], BabyMonitorSoundSensitivity.Medium,
            null, false, 30, 5, null), Earlier);
        db.BabyMonitorProfiles.Add(profile);
        await db.SaveChangesAsync();
        return new Users(direct.Id, through.Id, workflow.Id, scene, meter.Id, profile.Id);
    }

    private Scene Scene(Guid device, string capabilityKey)
    {
        var scene = new Scene(Guid.NewGuid(), $"Scene {Guid.NewGuid():N}", null, null, null, true, userId, Earlier);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, device, capabilityKey,
            """{"kind":2,"numberValue":40}""", Earlier));
        return scene;
    }

    private async Task<Guid> AddSceneAsync(Guid device, string capabilityKey)
    {
        await using var db = world.Open();
        var scene = Scene(device, capabilityKey);
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        return scene.Id;
    }

    private async Task<Guid> AddRenumberingAsync(Lamp lamp, DateTimeOffset at, int from, int to)
    {
        await using var db = world.Open();
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking, "outlet.channels", from, to),
        }, CapabilityDescriptorSerialization.Options);
        var recorded = new DeviceModelEvent(Guid.NewGuid(), lamp.DeviceId, lamp.SourceId, "capabilities-changed", "Breaking",
            null, null, deltas, at);
        db.DeviceModelEvents.Add(recorded);
        await db.SaveChangesAsync();
        return recorded.Id;
    }

    private static string Dimming(Guid device) => $$$"""
        {"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
        {"id":"set","blockTypeId":"SetProperty","position":{"x":1,"y":1},"configuration":{},"typeArguments":{"T":"Number"}}],
        "edges":[{"id":"e","sourceNodeId":"in","targetNodeId":"set","mappings":{
        "Target":{"type":"literal","literalValue":{"deviceId":"{{{device}}}","key":"light.brightness"}},
        "Value":{"type":"literal","literalValue":40} } }]}
        """;

    private static string Calling(Guid workflow) => JsonSerializer.Serialize(new
    {
        nodes = new[] { new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = workflow.ToString() } } },
        edges = Array.Empty<object>(),
    });

    private Task ReportAsync(Lamp lamp, DeviceType type, params string[] keys) => ReportAsync(lamp, Descriptor(type, keys));

    private async Task ReportAsync(Lamp lamp, CapabilityAvailabilityDescriptor descriptor)
    {
        await using var scope = world.Main.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDeviceModelGate>()
            .ApplyAsync(lamp.SourceId, ModelChangeOrigin.Discovery, descriptor, CancellationToken.None);
    }

    private async Task RaiseAsync(DeviceModelChanged change)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, change);
        await db.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<DeviceModelFinding>> OpenFindingsAsync(Guid device)
    {
        await using var db = world.Open();
        return await db.DeviceModelFindings.AsNoTracking()
            .Where(finding => finding.DeviceId == device && finding.ClearedAtUtc == null).ToListAsync();
    }

    private async Task<IReadOnlyList<(Guid Id, string Code, string Message)>> SnapshotAsync(Guid device) =>
        [.. (await OpenFindingsAsync(device)).OrderBy(finding => finding.Id).Select(finding => (finding.Id, finding.Code, finding.Message))];

    private async Task<IReadOnlyList<AutomationHold>> HoldsOfAsync(Guid automation)
    {
        await using var db = world.Open();
        return await db.AutomationHolds.AsNoTracking().Where(hold => hold.AutomationId == automation).ToListAsync();
    }

    private async Task<DateTimeOffset> UpdatedAtAsync(Guid automation)
    {
        await using var db = world.Open();
        return await db.Automations.AsNoTracking().Where(item => item.Id == automation).Select(item => item.UpdatedAtUtc).SingleAsync();
    }
}
