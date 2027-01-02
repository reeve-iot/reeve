using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class RemovedDeviceHoldDeliveryTests : IAsyncLifetime
{
    private const string Disabled = "automation.disabled";
    private static readonly DateTimeOffset Earlier = DeviceRemovedWorld.Now.AddHours(-1);

    private DeviceRemovedWorld world = null!;
    private Guid userId;

    public enum Removal
    {
        DeletedByAPerson,
        LastSourceDeleted,
        PluginInstanceDeleted,
        ReportedGoneByItsPlugin,
        MergedIntoAnother,
        OwnerDeleted,
        RetiredAndPurged,
    }

    private sealed record Doomed(Guid DeviceId, string Name, Guid InstanceId);

    public async ValueTask InitializeAsync()
    {
        world = await DeviceRemovedWorld.StartAsync();
        userId = Guid.NewGuid();
        await using var db = world.Open();
        db.SeedUser(userId);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Theory]
    [InlineData(Removal.DeletedByAPerson)]
    [InlineData(Removal.LastSourceDeleted)]
    [InlineData(Removal.PluginInstanceDeleted)]
    [InlineData(Removal.ReportedGoneByItsPlugin)]
    [InlineData(Removal.MergedIntoAnother)]
    [InlineData(Removal.OwnerDeleted)]
    [InlineData(Removal.RetiredAndPurged)]
    public async Task A_removal_stops_the_automation_that_needs_the_device_with_one_alert(Removal removal)
    {
        var doomed = await AddDoomedAsync(removal);
        var automation = await AddAutomationAsync(SwitchingOn(doomed.DeviceId));

        await RemoveAsync(removal, doomed);
        await world.AllDeliveredAsync();

        var stored = await StoredAsync(automation);
        stored.IsEnabled.Should().BeTrue();
        stored.Holds.Should().ContainSingle().Which.Should().Match<AutomationHold>(hold =>
            hold.Reason == AutomationDisabledReasons.DeviceRemoved && hold.Detail == $"Device '{doomed.Name}' was removed.");
        (await DisabledAuditsAsync()).Should().Be(1);
        (await AlertsAsync()).Should().Equal(Disabled);
    }

    [Fact]
    public async Task A_switched_off_automation_is_held_and_only_warns_about_the_missing_reference()
    {
        var device = await world.AddDeviceAsync();
        var automation = await AddAutomationAsync(SwitchingOn(device.Id), isEnabled: false);

        await RemoveByAPersonAsync(device.Id);
        await world.AllDeliveredAsync();

        var stored = await StoredAsync(automation);
        stored.IsEnabled.Should().BeFalse();
        stored.UpdatedAtUtc.Should().Be(Earlier);
        stored.Holds.Should().ContainSingle().Which.Reason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        (await DisabledAuditsAsync()).Should().Be(0);
        (await AlertsAsync()).Should().Equal(MissingReferenceAlerts.AutomationKind);
    }

    [Fact]
    public async Task A_removal_that_leaves_a_trigger_working_holds_nothing_and_warns()
    {
        var device = await world.AddDeviceAsync();
        var other = await world.AddDeviceAsync();
        var automation = await AddAutomationAsync("{}", triggerDevices: [device.Id, other.Id]);

        await RemoveByAPersonAsync(device.Id);
        await world.AllDeliveredAsync();

        var stored = await StoredAsync(automation);
        stored.Holds.Should().BeEmpty();
        stored.UpdatedAtUtc.Should().Be(Earlier);
        (await AlertsAsync()).Should().Equal(MissingReferenceAlerts.AutomationKind);
    }

    [Fact]
    public async Task An_automation_that_does_not_use_the_removed_device_is_not_written()
    {
        var device = await world.AddDeviceAsync();
        var other = await world.AddDeviceAsync();
        var automation = await AddAutomationAsync(SwitchingOn(other.Id));

        await RemoveByAPersonAsync(device.Id);
        await world.AllDeliveredAsync();

        var stored = await StoredAsync(automation);
        stored.Holds.Should().BeEmpty();
        stored.UpdatedAtUtc.Should().Be(Earlier);
        (await AlertsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Several_devices_removed_at_once_are_one_hold_settled_once()
    {
        var instanceId = Guid.NewGuid();
        var first = await world.AddDeviceAsync(instanceId);
        var second = await world.AddDeviceAsync(instanceId);
        var automation = await AddAutomationAsync(SwitchingOn(first.Id), triggerDevices: [second.Id]);

        await DeleteInstanceAsync(instanceId);
        await world.AllDeliveredAsync();

        (await StoredAsync(automation)).Holds.Should().ContainSingle()
            .Which.Detail.Should().Be("Device 'Lamp' and 1 more were removed.");
        (await DisabledAuditsAsync()).Should().Be(1);
        (await AlertsAsync()).Should().Equal(Disabled);
    }

    [Fact]
    public async Task A_later_removal_of_a_second_device_is_counted_in_the_hold()
    {
        var first = await world.AddDeviceAsync();
        var second = await world.AddDeviceAsync();
        var automation = await AddAutomationAsync(SwitchingOn(first.Id), triggerDevices: [second.Id]);
        await RemoveByAPersonAsync(first.Id);
        await world.AllDeliveredAsync();

        await RemoveByAPersonAsync(second.Id);
        await world.AllDeliveredAsync();

        (await StoredAsync(automation)).Holds.Should().ContainSingle()
            .Which.Detail.Should().Be("Device 'Lamp' and 1 more were removed.");
        (await DisabledAuditsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_hold_for_a_lost_function_of_the_removed_device_gives_way_to_the_removal()
    {
        var device = await world.AddDeviceAsync();
        var automation = await AddAutomationAsync(SwitchingOn(device.Id));
        await using (var db = world.Open())
        {
            db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), device.Id, "automation", automation, "trigger:one",
                "device.capability.missing", "Missing feature.", FindingSeverity.Error, null, Earlier));
            db.AutomationHolds.Add(new AutomationHold(automation, AutomationDisabledReasons.DeviceModel, "Missing feature.", Earlier));
            await db.SaveChangesAsync();
        }

        await RemoveByAPersonAsync(device.Id);
        await world.AllDeliveredAsync();

        (await StoredAsync(automation)).Holds.Should().ContainSingle()
            .Which.Reason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
    }

    [Fact]
    public async Task Hearing_of_a_removal_twice_changes_nothing()
    {
        var device = await world.AddDeviceAsync();
        var automation = await AddAutomationAsync(SwitchingOn(device.Id));
        await RemoveByAPersonAsync(device.Id);
        await world.AllDeliveredAsync();
        var held = await StoredAsync(automation);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            scope.ServiceProvider.GetRequiredService<IBusinessEvents>()
                .Raise(db, new DeviceRemoved([new RemovedDevice(device.Id, "Lamp")]));
            await db.SaveChangesAsync();
        }

        await world.AllDeliveredAsync();

        var again = await StoredAsync(automation);
        again.UpdatedAtUtc.Should().Be(held.UpdatedAtUtc);
        again.Holds.Should().ContainSingle().Which.Detail.Should().Be(held.Holds.Single().Detail);
        (await DisabledAuditsAsync()).Should().Be(1);
        (await AlertsAsync()).Should().Equal(Disabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_lifts_the_hold_the_absorbed_device_caused_however_often_it_is_heard(bool modelChangeFirst)
    {
        var absorbed = await world.AddDeviceAsync();
        var target = await world.AddDeviceAsync();
        await DeclareAsync(target.Id, "light.isOn");
        var automation = await AddAutomationAsync("{}");
        await using (var db = world.Open())
        {
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation, BuiltInTriggerTypes.StateChange,
                $$"""{"deviceId":"{{absorbed.Id}}","canonicalCapabilityKey":"light.isOn"}""", true, Earlier));
            db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), absorbed.Id, "automation", automation, "trigger:one",
                "device.capability.missing", "Missing feature.", FindingSeverity.Error, null, Earlier));
            db.AutomationHolds.Add(new AutomationHold(automation, AutomationDisabledReasons.DeviceModel, "Missing feature.", Earlier));
            await db.SaveChangesAsync();
        }

        await RaiseAsync(new AutomationHoldsChanged([automation], [], Earlier));
        (await OpenAlertsAsync()).Should().Equal(Disabled);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).MergeAsync(target.Id, absorbed.Id);
        }

        await world.AllDeliveredAsync();
        (await StoredAsync(automation)).Holds.Should().BeEmpty();
        (await OpenAlertsAsync()).Should().BeEmpty();

        Func<Task>[] heardAgain =
        [
            () => RaiseAsync(new DeviceModelChanged(target.Id, new ModelChangeCause.Settle())),
            () => RaiseAsync(new AutomationHoldCausesChanged([automation])),
        ];
        foreach (var hear in modelChangeFirst ? heardAgain : heardAgain.Reverse())
        {
            await hear();
        }

        (await StoredAsync(automation)).Holds.Should().BeEmpty();
        (await OpenAlertsAsync()).Should().BeEmpty();
    }

    private async Task RaiseAsync<TEvent>(TEvent happened)
        where TEvent : class
    {
        await using (var scope = world.Main.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, happened);
            await db.SaveChangesAsync();
        }

        await world.AllDeliveredAsync();
    }

    private async Task DeclareAsync(Guid deviceId, string capabilityKey)
    {
        var source = await SourceAsync(deviceId);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability(capabilityKey, CapabilityKind.Toggle, true, "On")]);
        await using var db = world.Open();
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Earlier, Earlier,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<string>> OpenAlertsAsync()
    {
        await using var db = world.Open();
        return await db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == Disabled).Select(row => row.Kind).ToListAsync();
    }

    [Theory]
    [InlineData(Removal.ReportedGoneByItsPlugin)]
    [InlineData(Removal.PluginInstanceDeleted)]
    public async Task Open_screens_are_told_that_the_device_is_gone(Removal removal)
    {
        var doomed = await AddDoomedAsync(removal);

        await RemoveAsync(removal, doomed);

        (await world.Changes.NextRemovedDeviceAsync()).Should().Be(doomed.DeviceId);
    }

    private async Task<Doomed> AddDoomedAsync(Removal removal)
    {
        if (removal == Removal.RetiredAndPurged)
        {
            return await AddRetiredAsync();
        }

        var instanceId = Guid.NewGuid();
        var device = await world.AddDeviceAsync(instanceId);
        return new Doomed(device.Id, "Lamp", instanceId);
    }

    private async Task<Doomed> AddRetiredAsync()
    {
        await using var db = world.Open();
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var retiredAt = DeviceRemovedWorld.Now.AddDays(-40);
        var source = new DeviceSource(instanceId, Guid.NewGuid().ToString("N"), "Light", "test", retiredAt.AddDays(-1));
        var original = new LogicalDevice(Guid.NewGuid(), "Light", "Old", null, source, retiredAt.AddDays(-1));
        var rehomed = LogicalDevice.RehomeSource(original, source.Id, "Switch", null, Guid.NewGuid(), retiredAt);
        db.LogicalDevices.AddRange(rehomed.From, rehomed.Target);
        await db.SaveChangesAsync();
        return new Doomed(rehomed.From.Id, "Old", instanceId);
    }

    private async Task RemoveAsync(Removal removal, Doomed doomed)
    {
        switch (removal)
        {
            case Removal.DeletedByAPerson:
                await RemoveByAPersonAsync(doomed.DeviceId);
                break;
            case Removal.LastSourceDeleted:
                await using (var scope = world.Main.CreateAsyncScope())
                {
                    await world.LogicalDevices(scope.ServiceProvider).RemoveSourceAsync((await SourceAsync(doomed.DeviceId)).Id);
                }

                break;
            case Removal.PluginInstanceDeleted:
                await DeleteInstanceAsync(doomed.InstanceId);
                break;
            case Removal.ReportedGoneByItsPlugin:
                await world.Sink(doomed.InstanceId)
                    .DeviceRemovedAsync((await SourceAsync(doomed.DeviceId)).ExternalId, CancellationToken.None);
                break;
            case Removal.MergedIntoAnother:
                var target = await world.AddDeviceAsync();
                await using (var scope = world.Main.CreateAsyncScope())
                {
                    await world.LogicalDevices(scope.ServiceProvider).MergeAsync(target.Id, doomed.DeviceId);
                }

                break;
            case Removal.OwnerDeleted:
                await DeleteOwnerAsync(doomed.DeviceId);
                break;
            case Removal.RetiredAndPurged:
                await PurgeAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(removal), removal, null);
        }
    }

    private async Task RemoveByAPersonAsync(Guid deviceId)
    {
        await using var scope = world.Main.CreateAsyncScope();
        await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(deviceId);
    }

    private async Task DeleteInstanceAsync(Guid instanceId)
    {
        await using var scope = world.Main.CreateAsyncScope();
        await world.Plugins(scope.ServiceProvider).DeleteInstanceAsync(userId, instanceId, CancellationToken.None);
    }

    private async Task DeleteOwnerAsync(Guid deviceId)
    {
        await using (var seed = world.Open())
        {
            seed.UserPresenceDevices.Add(new UserPresenceDevice(deviceId, userId, DeviceKind.Phone, null));
            await seed.SaveChangesAsync();
        }

        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var removal = new UserPresenceDeviceRemoval(db, Substitute.For<IDeviceModelGate>(),
            scope.ServiceProvider.GetRequiredService<IBusinessEvents>());
        await using var transaction = await db.Database.BeginTransactionAsync();
        await removal.RemoveInTransactionAsync(userId, CancellationToken.None);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private async Task PurgeAsync()
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var purger = new RetiredDevicePurger(db,
            GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal), [],
            scope.ServiceProvider.GetRequiredService<IBusinessEvents>(), NullLogger<RetiredDevicePurger>.Instance);
        (await purger.PurgeAsync(TimeSpan.FromDays(30), DeviceRemovedWorld.Now, CancellationToken.None)).Should().Be(1);
    }

    private async Task<DeviceSource> SourceAsync(Guid deviceId)
    {
        await using var db = world.Open();
        return await db.LogicalDevices.AsNoTracking().Where(device => device.Id == deviceId)
            .SelectMany(device => device.Sources).SingleAsync();
    }

    private static string SwitchingOn(Guid device) => $$$"""
        {"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
        {"id":"set","blockTypeId":"SetProperty","position":{"x":1,"y":1},"configuration":{},"typeArguments":{"T":"Boolean"}}],
        "edges":[{"id":"e","sourceNodeId":"in","targetNodeId":"set","mappings":{
        "Target":{"type":"literal","literalValue":{"deviceId":"{{{device}}}","key":"light.isOn"}},
        "Value":{"type":"literal","literalValue":true} } }]}
        """;

    private async Task<Guid> AddAutomationAsync(string definition, bool isEnabled = true, params Guid[] triggerDevices)
    {
        await using var db = world.Open();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Hall light", null, definition, null, null, true, userId, Earlier);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Hall light", null, workflow.Id, null, isEnabled, false, userId, Earlier);
        db.Automations.Add(automation);
        foreach (var device in triggerDevices)
        {
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, BuiltInTriggerTypes.StateChange,
                $$"""{"deviceId":"{{device}}"}""", true, Earlier));
        }

        await db.SaveChangesAsync();
        return automation.Id;
    }

    private async Task<Automation> StoredAsync(Guid automationId)
    {
        await using var db = world.Open();
        return await db.Automations.AsNoTracking().Include(item => item.Holds).SingleAsync(item => item.Id == automationId);
    }

    private async Task<int> DisabledAuditsAsync()
    {
        await using var db = world.Open();
        return await db.AuditEntries.CountAsync(entry => entry.EventType == Disabled);
    }

    private async Task<IReadOnlyList<string>> AlertsAsync()
    {
        await using var db = world.Open();
        string[] kinds = [Disabled, MissingReferenceAlerts.AutomationKind];
        return await db.AlertRows.AsNoTracking().Where(row => kinds.Contains(row.Kind)).Select(row => row.Kind).ToListAsync();
    }
}
