using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class AutomationHoldSweepTests
{
    private static readonly DateTimeOffset Earlier = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Earlier.AddHours(1);

    private readonly string _database = Guid.NewGuid().ToString("n");
    private readonly Guid _removedDevice = Guid.NewGuid();

    private sealed record Seeded(Guid Running, Guid SwitchedOff, Guid Unaffected);

    [Fact]
    public async Task A_running_automation_on_a_removed_device_is_held_and_reported_stopped()
    {
        var seeded = await SeedAsync();

        var changes = await SweepAsync(DevicesKnowing());

        changes.OfType<HoldChange.Stopped>().Should().ContainSingle().Which.AutomationId.Should().Be(seeded.Running);
        var stored = await StoredAsync(seeded.Running);
        stored.IsEnabled.Should().BeTrue();
        stored.UpdatedAtUtc.Should().Be(Now);
        stored.Holds.Should().ContainSingle().Which.Should().Match<AutomationHold>(hold =>
            hold.Reason == AutomationDisabledReasons.DeviceRemoved && hold.Detail == "Device 'Hall lamp' was removed.");
    }

    [Fact]
    public async Task A_switched_off_automation_is_held_without_being_reported()
    {
        var seeded = await SeedAsync();

        var changes = await SweepAsync(DevicesKnowing());

        changes.Select(change => change.AutomationId).Should().NotContain(seeded.SwitchedOff);
        var stored = await StoredAsync(seeded.SwitchedOff);
        stored.Holds.Should().ContainSingle();
        stored.IsEnabled.Should().BeFalse();
        stored.UpdatedAtUtc.Should().Be(Earlier);
    }

    [Fact]
    public async Task An_automation_that_uses_no_removed_device_gets_no_hold()
    {
        var seeded = await SeedAsync();

        await SweepAsync(DevicesKnowing());

        (await StoredAsync(seeded.Unaffected)).Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_sweep_writes_nothing_even_on_a_replica_that_cannot_name_the_device()
    {
        var seeded = await SeedAsync();
        await SweepAsync(DevicesKnowing());

        var changes = await SweepAsync(DeviceState.Load([]), Now.AddHours(1));

        changes.Should().BeEmpty();
        var stored = await StoredAsync(seeded.Running);
        stored.UpdatedAtUtc.Should().Be(Now);
        stored.Holds.Single().Detail.Should().Be("Device 'Hall lamp' was removed.");
    }

    [Fact]
    public async Task A_replica_that_started_after_the_removal_names_the_device_by_its_id()
    {
        var seeded = await SeedAsync();

        await SweepAsync(DeviceState.Load([]));

        (await StoredAsync(seeded.Running)).Holds.Single().Detail.Should().Be($"Device {_removedDevice:D} was removed.");
    }

    [Fact]
    public async Task A_device_that_comes_back_lifts_the_hold_and_the_switched_on_automation_runs_again()
    {
        var seeded = await SeedAsync();
        await SweepAsync(DevicesKnowing());
        await using (var db = TestDbContextFactory.Create(_database, ensureFresh: false))
        {
            LogicalDeviceTestBuilder.AddLogicalDevice(db, _removedDevice, "ext-back", "Hall lamp", "Light", null,
                DeviceAvailability.Online, Earlier);
            await db.SaveChangesAsync();
        }

        var changes = await SweepAsync(DevicesKnowing(), Now.AddHours(1));

        changes.OfType<HoldChange.Resumed>().Should().ContainSingle().Which.AutomationId.Should().Be(seeded.Running);
        var stored = await StoredAsync(seeded.Running);
        stored.Holds.Should().BeEmpty();
        stored.UpdatedAtUtc.Should().Be(Now.AddHours(1));
        (await StoredAsync(seeded.SwitchedOff)).Holds.Should().BeEmpty();
        await using var check = TestDbContextFactory.Create(_database, ensureFresh: false);
        (await check.AuditEntries.CountAsync(entry => entry.EventType == "automation.resumed")).Should().Be(1);
    }

    [Fact]
    public async Task A_hold_missing_for_an_open_finding_is_placed_by_the_sweep()
    {
        var seeded = await SeedAsync();
        await using (var db = TestDbContextFactory.Create(_database, ensureFresh: false))
        {
            var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
            db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), device, "automation", seeded.Unaffected, "trigger:one",
                "device.capability.missing", "Missing feature.", FindingSeverity.Error, null, Earlier));
            await db.SaveChangesAsync();
        }

        await SweepAsync(DevicesKnowing());

        (await StoredAsync(seeded.Unaffected)).Holds.Should().ContainSingle().Which.Should().Match<AutomationHold>(hold =>
            hold.Reason == AutomationDisabledReasons.DeviceModel && hold.Detail == "Missing feature.");
    }

    private async Task<Seeded> SeedAsync()
    {
        await using var db = await TestDbContextFactory.CreateAsync(_database);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wf", null, "{}", null, null, true, userId, Earlier, null);
        await db.SeedWorkflowAsync(workflow);

        var onRemovedDevice = $$"""{"deviceId":"{{_removedDevice}}"}""";
        var running = Add(db, workflow.Id, userId, onRemovedDevice);
        var switchedOff = Add(db, workflow.Id, userId, onRemovedDevice);
        switchedOff.SetEnabled(false, Earlier);
        var present = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "ext-present", "Desk lamp", "Light", null, DeviceAvailability.Online, Earlier);
        var unaffected = Add(db, workflow.Id, userId, $$"""{"deviceId":"{{present.Id}}"}""");
        await db.SaveChangesAsync();

        return new Seeded(running.Id, switchedOff.Id, unaffected.Id);
    }

    private static Automation Add(ReeveDbContext db, Guid workflowId, Guid userId, string configuration)
    {
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflowId, null, true, false, userId, Earlier);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, BuiltInTriggerTypes.StateChange, configuration, true, Earlier));
        return automation;
    }

    private DeviceState DevicesKnowing() =>
        DeviceState.Load([], DeviceState.Load([new DeviceRow(_removedDevice, "Hall lamp", "Light", null, [])]));

    private async Task<IReadOnlyList<HoldChange>> SweepAsync(DeviceState devices, DateTimeOffset? at = null)
    {
        await using var db = TestDbContextFactory.Create(_database, ensureFresh: false);
        var sut = new AutomationHoldSweep(db, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new FakeConfigView<DeviceState>(devices),
            new TestClock(at ?? Now));
        return await sut.RunAsync(CancellationToken.None);
    }

    private async Task<Automation> StoredAsync(Guid automationId)
    {
        await using var db = TestDbContextFactory.Create(_database, ensureFresh: false);
        return await db.Automations.AsNoTracking().Include(item => item.Holds).SingleAsync(item => item.Id == automationId);
    }
}
