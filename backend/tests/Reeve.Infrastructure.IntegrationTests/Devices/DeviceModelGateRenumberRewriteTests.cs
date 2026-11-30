using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelGateRenumberRewriteTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Rig(string Name, Guid Plugin, Guid DeviceId, Guid SourceId, Guid AutomationId, Guid TriggerId, Guid SceneId, Guid LabelId);

    private static CapabilityAvailabilityDescriptor Strip(int movedNumber, DeviceType type = DeviceType.Outlet) => new(type,
    [
        new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(1, "sock-1", "Socket 1"), new ChannelDeclaration(movedNumber, "sock-3", "Socket")],
        },
    ]);

    private static async Task<Rig> SeedAsync(string testName, DeviceType storedType = DeviceType.Outlet, bool secondSourceDeclaresThree = false)
    {
        var name = $"{testName}-{Guid.NewGuid():N}";
        var plugin = Guid.NewGuid();
        var user = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync(name);
        db.SeedPluginInstance(plugin);
        await db.SeedUserAsync(user);
        var source = new DeviceSource(plugin, name, storedType.ToString(), null, Now);
        var device = new LogicalDevice(deviceId, storedType.ToString(), "Strip", null, source, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Strip(3, storedType), CapabilityDescriptorSerialization.Options)));
        if (secondSourceDeclaresThree)
        {
            var second = new DeviceSource(plugin, $"{name}-second", "Outlet", null, Now);
            device.AttachSource(second, Now.AddSeconds(1));
            db.DeviceCurrentStates.Add(new DeviceCurrentState(second.Id, null, Now, Now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Strip(3), CapabilityDescriptorSerialization.Options)));
        }
        var workflow = SeededWorkflow.New(Guid.NewGuid(), $"WF-{Guid.NewGuid():N}", null, "{}", null, null, true, user, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), $"Auto-{Guid.NewGuid():N}", null, workflow.Id, null, true, false, user, Now);
        db.Automations.Add(automation);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = "outlet.channels[3].isOn", toValue = "true" }), true, Now);
        db.AutomationTriggers.Add(trigger);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = "outlet.channels[1].isOn", toValue = "true" }), true, Now));
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, user, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "outlet.channels[3].isOn", """{"kind":0,"boolValue":true}""", Now));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "outlet.channels[1].isOn", """{"kind":0,"boolValue":false}""", Now));
        db.Scenes.Add(scene);
        var label = new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 3, "Coffee machine");
        db.DeviceChannelLabels.Add(label);
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "Lamp"));
        await db.SaveChangesAsync();
        return new Rig(name, plugin, deviceId, source.Id, automation.Id, trigger.Id, scene.Id, label.Id);
    }

    private static ReeveDbContext Open(Rig rig) => TestDbContextFactory.Create(rig.Name, ensureFresh: false);

    private static DeviceModelGate Gate(ReeveDbContext db, IDeviceModelJobStore? jobs = null)
    {
        var signal = new DeviceModelJobSignal();
        return GateTestKit.Gate(db, jobs ?? new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
    }

    private static Task<DeviceModelGateResult> RenumberAsync(ReeveDbContext db, Rig rig) =>
        Gate(db).ApplyAsync(rig.SourceId, ModelChangeOrigin.Discovery, Strip(4), CancellationToken.None);

    private static async Task DrainWorkerAsync(Rig rig)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Open(rig));
        services.AddSingleton<IDeviceModelJobSignal>(new DeviceModelJobSignal());
        services.AddScoped<IDeviceModelJobStore, EfDeviceModelJobStore>();
        services.AddScoped<IDeviceModelFindingStore, EfDeviceModelFindingStore>();
        services.AddScoped<IDeviceReferenceSource, AutomationTriggerReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, SceneActionReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, ChannelLabelReferenceSource>();
        services.AddSingleton(clock);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IAutomationTriggerReloader>());
        services.AddSingleton(Substitute.For<IDeviceModelFindingDeltaNotifier>());
        services.AddSingleton(Substitute.For<IDeviceModelAlerts>());
        services.AddSingleton(Substitute.For<IDeviceModelRedescribeHandler>());
        services.AddScoped<IDeviceModelRevalidator, DeviceModelRevalidator>();
        await using var provider = services.BuildServiceProvider();
        var worker = new DeviceModelJobWorker(provider.GetRequiredService<IServiceScopeFactory>(), new DeviceModelJobSignal(),
            Options.Create(new CoordinationOptions()), Options.Create(new DeviceModelOptions()), NullLogger<DeviceModelJobWorker>.Instance, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), new Reeve.Tests.Shared.TestTriggerSync.SettablePhase());
        for (var turn = 0; turn < 20 && await worker.RunOneAsync(CancellationToken.None); turn++) { }
    }

    private static string KeyOf(AutomationTrigger trigger) =>
        JsonNode.Parse(trigger.ConfigurationJson)!["canonicalCapabilityKey"]!.GetValue<string>();

    [Fact]
    public async Task A_renumber_rewrites_the_trigger_the_scene_action_and_the_label_in_the_gate_commit()
    {
        var rig = await SeedAsync(nameof(A_renumber_rewrites_the_trigger_the_scene_action_and_the_label_in_the_gate_commit));
        await using var db = Open(rig);

        await RenumberAsync(db, rig);

        await using var check = Open(rig);
        var triggers = await check.AutomationTriggers.AsNoTracking().Where(item => item.AutomationId == rig.AutomationId).ToListAsync();
        triggers.Select(KeyOf).Should().BeEquivalentTo("outlet.channels[4].isOn", "outlet.channels[1].isOn");
        var moved = triggers.Single(item => item.Id == rig.TriggerId);
        JsonNode.Parse(moved.ConfigurationJson)!["toValue"]!.GetValue<string>().Should().Be("true", "only the key moves");
        JsonNode.Parse(moved.ConfigurationJson)!["deviceId"]!.GetValue<string>().Should().Be(rig.DeviceId.ToString());
        (await check.SceneDeviceActions.AsNoTracking().Where(item => item.SceneId == rig.SceneId).Select(item => item.CapabilityKey).ToListAsync())
            .Should().BeEquivalentTo("outlet.channels[4].isOn", "outlet.channels[1].isOn");
        var labels = await check.DeviceChannelLabels.AsNoTracking().Where(item => item.LogicalDeviceId == rig.DeviceId).ToListAsync();
        labels.Should().ContainSingle(item => item.Id == rig.LabelId).Which.ChannelIndex.Should().Be(4);
        labels.Should().ContainSingle(item => item.FriendlyName == "Lamp").Which.ChannelIndex.Should().Be(1);
    }

    [Fact]
    public async Task The_scan_after_a_rewriting_renumber_raises_no_finding_and_disables_nothing()
    {
        var rig = await SeedAsync(nameof(The_scan_after_a_rewriting_renumber_raises_no_finding_and_disables_nothing));
        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        await DrainWorkerAsync(rig);

        await using var check = Open(rig);
        (await check.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync()).Should().BeEmpty();
        var automation = await check.Automations.AsNoTracking().SingleAsync(item => item.Id == rig.AutomationId);
        automation.IsEnabled.Should().BeTrue();
        automation.ModelDisabledAtUtc.Should().BeNull();
        (await check.DeviceModelJobs.AsNoTracking().Where(item => item.DeviceId == rig.DeviceId).ToListAsync())
            .Should().NotBeEmpty().And.OnlyContain(item => item.State == DeviceModelJobStates.Done);
    }

    [Fact]
    public async Task The_rewrite_leaves_the_resume_marker_of_a_model_disabled_automation_set()
    {
        var rig = await SeedAsync(nameof(The_rewrite_leaves_the_resume_marker_of_a_model_disabled_automation_set));
        await using (var seed = Open(rig))
        {
            (await seed.Automations.SingleAsync(item => item.Id == rig.AutomationId)).DisableForDeviceModel(Now);
            await seed.SaveChangesAsync();
        }
        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        await using var check = Open(rig);
        var automation = await check.Automations.AsNoTracking().SingleAsync(item => item.Id == rig.AutomationId);
        automation.ModelResumeEligible.Should().BeTrue("a host rewrite is not an operator edit");
        automation.ModelDisabledAtUtc.Should().NotBeNull();
        (await check.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == rig.TriggerId)).Should().Match<AutomationTrigger>(
            item => KeyOf(item) == "outlet.channels[4].isOn");
    }

    [Fact]
    public async Task The_model_event_lists_every_rewritten_reference_and_each_rewrite_writes_an_audit_row()
    {
        var rig = await SeedAsync(nameof(The_model_event_lists_every_rewritten_reference_and_each_rewrite_writes_an_audit_row));
        Guid? eventId;
        await using (var db = Open(rig)) eventId = (await RenumberAsync(db, rig)).EventId;

        await using var check = Open(rig);
        var json = await check.Database.SqlQueryRaw<string>("SELECT rewrites::text AS \"Value\" FROM core.device_model_events WHERE id = {0}", eventId!.Value)
            .SingleAsync();
        var rewrites = JsonNode.Parse(json)!.AsArray().Select(item => item!.AsObject()).ToList();
        rewrites.Should().HaveCount(3);
        rewrites.Should().ContainSingle(item => item["objectType"]!.GetValue<string>() == "automation"
            && item["objectId"]!.GetValue<string>() == rig.AutomationId.ToString()
            && item["oldReference"]!.GetValue<string>().Contains("outlet.channels[3].isOn")
            && item["newReference"]!.GetValue<string>().Contains("outlet.channels[4].isOn"));
        rewrites.Should().ContainSingle(item => item["objectType"]!.GetValue<string>() == "scene" && item["objectId"]!.GetValue<string>() == rig.SceneId.ToString());
        rewrites.Should().ContainSingle(item => item["objectType"]!.GetValue<string>() == "device" && item["objectId"]!.GetValue<string>() == rig.DeviceId.ToString());
        (await check.AuditEntries.AsNoTracking().CountAsync(item => item.EventType == "device.channel.rewritten")).Should().Be(3);
    }

    [Fact]
    public async Task A_failure_after_the_rewrites_rolls_back_the_descriptor_and_the_rewrites_together()
    {
        var rig = await SeedAsync(nameof(A_failure_after_the_rewrites_rolls_back_the_descriptor_and_the_rewrites_together));
        await using (var db = Open(rig))
        {
            db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), Guid.NewGuid(), "outlet.channels", 9, "Orphan"));

            var act = () => RenumberAsync(db, rig);

            await act.Should().ThrowAsync<DbUpdateException>();
        }

        await using var check = Open(rig);
        (await check.AutomationTriggers.AsNoTracking().Where(item => item.AutomationId == rig.AutomationId).ToListAsync()).Select(KeyOf)
            .Should().BeEquivalentTo("outlet.channels[3].isOn", "outlet.channels[1].isOn");
        (await check.SceneDeviceActions.AsNoTracking().Select(item => item.CapabilityKey).ToListAsync())
            .Should().BeEquivalentTo("outlet.channels[3].isOn", "outlet.channels[1].isOn");
        (await check.DeviceChannelLabels.AsNoTracking().SingleAsync(item => item.Id == rig.LabelId)).ChannelIndex.Should().Be(3);
        var stored = (await check.DeviceCurrentStates.AsNoTracking().SingleAsync(item => item.DeviceSourceId == rig.SourceId))
            .CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)!;
        stored.Capabilities.Single().Channels!.Select(item => item.Number).Should().BeEquivalentTo([1, 3]);
        (await check.DeviceModelEvents.CountAsync(item => item.DeviceId == rig.DeviceId)).Should().Be(0);
        (await check.AuditEntries.CountAsync(item => item.EventType == "device.channel.rewritten")).Should().Be(0);
    }

    [Fact]
    public async Task A_scan_in_flight_does_not_deadlock_with_the_rewrite()
    {
        var rig = await SeedAsync(nameof(A_scan_in_flight_does_not_deadlock_with_the_rewrite));
        await using var scan = Open(rig);
        await using var scanTransaction = await scan.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireAsync(scan, [rig.DeviceId], CancellationToken.None);
        await using var db = Open(rig);

        var apply = RenumberAsync(db, rig);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);

        apply.IsCompleted.Should().BeFalse("the rewrite waits for the scan's revalidation lock");
        (await AutomationLockProbe.RowIsFreeAsync(rig.Name, "automation.automations", rig.AutomationId))
            .Should().BeTrue("the rewrite takes advisory locks before any automation row");
        (await AutomationLockProbe.RowIsFreeAsync(rig.Name, "core.logical_devices", rig.DeviceId))
            .Should().BeTrue("a scan inserting a finding needs the device row");
        await AutomationModelBlock.LockAsync(scan, [rig.AutomationId], CancellationToken.None);
        await scan.AutomationTriggers.Where(item => item.Id == rig.TriggerId).ExecuteUpdateAsync(update => update.SetProperty(
            item => item.ConfigurationJson,
            JsonSerializer.Serialize(new { deviceId = rig.DeviceId, canonicalCapabilityKey = "outlet.channels[3].isOn", toValue = "false" })));
        await scanTransaction.CommitAsync();

        await apply.WaitAsync(TimeSpan.FromSeconds(30));
        await using var check = Open(rig);
        var trigger = await check.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == rig.TriggerId);
        KeyOf(trigger).Should().Be("outlet.channels[4].isOn");
        JsonNode.Parse(trigger.ConfigurationJson)!["toValue"]!.GetValue<string>().Should().Be("false", "the rewrite starts from the saved row");
    }

    [Fact]
    public async Task An_operator_save_holding_the_automation_row_is_waited_for_and_its_edit_survives_the_rewrite()
    {
        var rig = await SeedAsync(nameof(An_operator_save_holding_the_automation_row_is_waited_for_and_its_edit_survives_the_rewrite));
        await using var save = await AutomationLockProbe.HoldAsync(rig.Name, rig.AutomationId);
        await using var db = Open(rig);

        var apply = RenumberAsync(db, rig);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);

        apply.IsCompleted.Should().BeFalse("the rewrite waits for the automation row the save holds");
        await save.Context.AutomationTriggers.Where(item => item.Id == rig.TriggerId).ExecuteUpdateAsync(update => update.SetProperty(
            item => item.ConfigurationJson,
            JsonSerializer.Serialize(new { deviceId = rig.DeviceId, canonicalCapabilityKey = "outlet.channels[3].isOn", toValue = "false" })));
        await save.ReleaseAsync();

        await apply.WaitAsync(TimeSpan.FromSeconds(30));
        await using var check = Open(rig);
        var trigger = await check.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == rig.TriggerId);
        KeyOf(trigger).Should().Be("outlet.channels[4].isOn");
        JsonNode.Parse(trigger.ConfigurationJson)!["toValue"]!.GetValue<string>().Should().Be("false", "the save committed first and the rewrite keeps it");
    }

    [Fact]
    public async Task A_channel_another_source_still_declares_keeps_its_references()
    {
        var rig = await SeedAsync(nameof(A_channel_another_source_still_declares_keeps_its_references), secondSourceDeclaresThree: true);
        Guid? eventId;
        await using (var db = Open(rig)) eventId = (await RenumberAsync(db, rig)).EventId;

        await using var check = Open(rig);
        (await check.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == rig.TriggerId)).Should().Match<AutomationTrigger>(
            item => KeyOf(item) == "outlet.channels[3].isOn");
        (await check.SceneDeviceActions.AsNoTracking().Where(item => item.SceneId == rig.SceneId).Select(item => item.CapabilityKey).ToListAsync())
            .Should().Contain("outlet.channels[3].isOn");
        (await check.DeviceChannelLabels.AsNoTracking().SingleAsync(item => item.Id == rig.LabelId)).ChannelIndex.Should().Be(3);
        (await check.AuditEntries.CountAsync(item => item.EventType == "device.channel.rewritten")).Should().Be(0);
        (await check.Database.SqlQueryRaw<string>("SELECT rewrites::text AS \"Value\" FROM core.device_model_events WHERE id = {0}", eventId!.Value)
            .SingleAsync()).Should().Be("[]");
    }

    [Fact]
    public async Task A_replacement_list_whose_sources_are_gone_does_not_stop_the_rewrite()
    {
        var rig = await SeedAsync(nameof(A_replacement_list_whose_sources_are_gone_does_not_stop_the_rewrite));
        var request = new CollapseRequest(rig.Plugin, rig.Name, [new CollapseReplacement($"gone-{rig.Name}", null, null, rig.Name, 1)], []);
        await using var db = Open(rig);

        var result = await Gate(db).ApplyCollapsingAsync(rig.SourceId, ModelChangeOrigin.Discovery, Strip(4), request, null, CancellationToken.None);

        result.Collapse.Should().BeNull("every replaced source is already gone");
        await using var check = Open(rig);
        (await check.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == rig.TriggerId)).Should().Match<AutomationTrigger>(
            item => KeyOf(item) == "outlet.channels[4].isOn");
        (await check.DeviceChannelLabels.AsNoTracking().SingleAsync(item => item.Id == rig.LabelId)).ChannelIndex.Should().Be(4);
    }

    [Fact]
    public async Task A_report_that_assigns_the_type_and_renumbers_takes_the_revalidation_lock_before_the_device_row()
    {
        var rig = await SeedAsync(nameof(A_report_that_assigns_the_type_and_renumbers_takes_the_revalidation_lock_before_the_device_row),
            DeviceType.Unknown);
        await using var scan = Open(rig);
        await using var scanTransaction = await scan.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireAsync(scan, [rig.DeviceId], CancellationToken.None);
        await using var db = Open(rig);

        var apply = Gate(db).ApplyAsync(rig.SourceId, ModelChangeOrigin.Discovery, Strip(4, DeviceType.Outlet), CancellationToken.None);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);

        apply.IsCompleted.Should().BeFalse("the gate waits for the scan's revalidation lock");
        (await AutomationLockProbe.RowIsFreeAsync(rig.Name, "core.logical_devices", rig.DeviceId))
            .Should().BeTrue("a scan inserting a finding needs the device row, so the type is not written before the lock");
        await scanTransaction.CommitAsync();

        await apply.WaitAsync(TimeSpan.FromSeconds(30));
        await using var check = Open(rig);
        (await check.LogicalDevices.AsNoTracking().SingleAsync(item => item.Id == rig.DeviceId)).DeviceType.Should().Be("Outlet");
        (await check.AutomationTriggers.AsNoTracking().SingleAsync(item => item.Id == rig.TriggerId)).Should().Match<AutomationTrigger>(
            item => KeyOf(item) == "outlet.channels[4].isOn");
    }
}
