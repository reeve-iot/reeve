using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Devices.Reconciling;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.MissingReferences;

[Collection("InfrastructureIntegration")]
public sealed class RemovedDeviceAutomationsTests
{
    private static readonly DateTimeOffset Earlier = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Earlier.AddHours(1);

    private readonly string _database = Guid.NewGuid().ToString("n");
    private readonly Guid _removedDevice = Guid.NewGuid();

    private sealed record Seeded(Guid Running, Guid ModelDisabled, Guid SwitchedOff, Guid AlreadyStopped, Guid Unaffected);

    [Fact]
    public async Task A_running_automation_on_a_removed_device_is_stopped()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Should().ContainSingle(item => item.Id == seeded.Running);
        var row = await StoredAsync(seeded.Running);
        row.IsEnabled.Should().BeFalse();
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.DisabledDetail.Should().Be("Device 'Hall lamp' was removed.");
        row.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task An_automation_disabled_for_the_device_model_becomes_stopped_for_the_removed_device()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Should().ContainSingle(item => item.Id == seeded.ModelDisabled);
        var row = await StoredAsync(seeded.ModelDisabled);
        row.IsEnabled.Should().BeFalse();
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.ModelDisabledAtUtc.Should().BeNull();
        row.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public async Task An_automation_switched_off_by_the_operator_is_left_alone()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Select(item => item.Id).Should().NotContain(seeded.SwitchedOff);
        var row = await StoredAsync(seeded.SwitchedOff);
        row.IsEnabled.Should().BeFalse();
        row.DisabledReason.Should().BeNull();
        row.UpdatedAtUtc.Should().Be(Earlier);
    }

    [Fact]
    public async Task An_automation_already_stopped_for_a_removed_device_is_not_reported_again()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Select(item => item.Id).Should().NotContain(seeded.AlreadyStopped);
        var row = await StoredAsync(seeded.AlreadyStopped);
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.DisabledDetail.Should().Be("Stopped before.");
        row.UpdatedAtUtc.Should().Be(Earlier);
    }

    [Fact]
    public async Task An_automation_that_uses_no_removed_device_keeps_running()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Select(item => item.Id).Should().NotContain(seeded.Unaffected);
        var row = await StoredAsync(seeded.Unaffected);
        row.IsEnabled.Should().BeTrue();
        row.DisabledReason.Should().BeNull();
    }

    [Fact]
    public async Task A_second_stop_reports_nothing()
    {
        var seeded = await SeedAsync();
        var first = await StopAsync();

        var second = await StopAsync();

        first.Select(item => item.Id).Should().BeEquivalentTo([seeded.Running, seeded.ModelDisabled]);
        second.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_has_not_loaded_the_removal_yet_names_the_device()
    {
        var seeded = await SeedAsync();

        await StopAsync(DevicesBefore());

        (await StoredAsync(seeded.Running)).DisabledDetail.Should().Be("Device 'Hall lamp' was removed.");
    }

    [Fact]
    public async Task A_replica_that_started_after_the_removal_names_the_device_by_its_id()
    {
        var seeded = await SeedAsync();

        await StopAsync(DeviceState.Load([]));

        (await StoredAsync(seeded.Running)).DisabledDetail.Should().Be($"Device {_removedDevice:D} was removed.");
    }

    private async Task<Seeded> SeedAsync()
    {
        await using var db = await TestDbContextFactory.CreateAsync(_database);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wf", null, "{}", null, null, true, userId, Earlier, null);
        await db.SeedWorkflowAsync(workflow);

        var onRemovedDevice = $$"""{"deviceId":"{{_removedDevice}}"}""";
        var running = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        var modelDisabled = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        modelDisabled.DisableForDeviceModel(Earlier);
        var switchedOff = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        switchedOff.SetEnabled(false, Earlier);
        var alreadyStopped = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        alreadyStopped.DisableForRemovedDevice(Earlier, "Stopped before.");
        var present = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "ext-present", "Desk lamp", "Light", null, DeviceAvailability.Online, Earlier);
        var unaffected = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, $$"""{"deviceId":"{{present.Id}}"}""");
        await db.SaveChangesAsync();

        return new Seeded(running.Id, modelDisabled.Id, switchedOff.Id, alreadyStopped.Id, unaffected.Id);
    }

    private static Automation Add(ReeveDbContext db, Guid workflowId, Guid userId, string triggerType, string configuration)
    {
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflowId, null, true, false, userId, Earlier);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, triggerType, configuration, true, Earlier));
        return automation;
    }

    private DeviceState DevicesBefore() => DeviceState.Load([new DeviceRow(_removedDevice, "Hall lamp", "Light", null, [])]);

    private Task<IReadOnlyList<DisabledAutomation>> StopAsync() => StopAsync(DeviceState.Load([], DevicesBefore()));

    private async Task<IReadOnlyList<DisabledAutomation>> StopAsync(DeviceState devices)
    {
        await using var db = TestDbContextFactory.Create(_database, ensureFresh: false);
        var sut = new RemovedDeviceAutomations(db, db.WorkflowStore(), Substitute.For<IDeviceModelAlerts>(), new FakeConfigView<DeviceState>(devices), new TestClock(Now));
        return await sut.StopAsync(CancellationToken.None);
    }

    private async Task<Automation> StoredAsync(Guid automationId)
    {
        await using var db = TestDbContextFactory.Create(_database, ensureFresh: false);
        return await db.Automations.AsNoTracking().SingleAsync(item => item.Id == automationId);
    }
}
