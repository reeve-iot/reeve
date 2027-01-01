using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class AutomationHoldSettlementTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);
    private const string Removed = AutomationDisabledReasons.DeviceRemoved;
    private const string Model = AutomationDisabledReasons.DeviceModel;

    private sealed record Stage(string Database, Guid UserId, Guid AutomationId, Guid WorkflowId, Guid TriggerId,
        Guid TriggerDevice, Guid OtherDevice);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_holds_keep_the_automation_stopped_until_both_are_lifted(bool deviceReturnsFirst)
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await AddErrorAsync(stage);
        var placed = await SweepAsync(stage);
        placed.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Stopped>().Which.Holds.Select(hold => hold.Reason)
            .Should().Equal(Removed, Model);

        await (deviceReturnsFirst ? ReturnTriggerDeviceAsync(stage) : ClearErrorAsync(stage));
        var first = await SweepAsync(stage);

        first.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Reworded>();
        (await RunsAsync(stage)).Should().BeFalse();
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);

        await (deviceReturnsFirst ? ClearErrorAsync(stage) : ReturnTriggerDeviceAsync(stage));
        var second = await SweepAsync(stage);

        second.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Resumed>();
        (await RunsAsync(stage)).Should().BeTrue();
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task The_alert_of_a_second_hold_names_both_causes_in_one_fixed_order()
    {
        var stage = await SeedAsync();
        var registry = Substitute.For<IAlertRegistry>();
        await AddErrorAsync(stage);
        await SweepAsync(stage, registry);
        await RemoveTriggerDeviceAsync(stage);

        await SweepAsync(stage, registry);

        var raised = registry.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<AlertRaiseRequest>().ToList();
        raised.Should().HaveCount(2);
        raised[0].OnlyWhileOpen.Should().BeFalse();
        raised[1].OnlyWhileOpen.Should().BeTrue("a further cause does not report the stop again");
        var message = raised[1].Payload.Message;
        message.Should().Contain("Hall lamp").And.Contain("Missing feature");
        message.IndexOf("Hall lamp", StringComparison.Ordinal).Should().BeLessThan(message.IndexOf("Missing feature", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_save_itself_does_not_start_an_automation_when_it_swaps_one_cause_for_another()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        var ranDuringTheScan = true;
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        revalidator.ReadReferencedDeviceIdsAsync("automation", stage.AutomationId, Arg.Any<CancellationToken>()).Returns([]);
        revalidator.RevalidateObjectAsync("automation", stage.AutomationId, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                ranDuringTheScan = await RunsAsync(stage);
                await AddErrorAsync(stage);
            });
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var reported = new List<HoldChange>();
        alerts.AutomationHoldsChangedAsync(Arg.Do<IReadOnlyCollection<HoldChange>>(reported.AddRange), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var db = Open(stage);

        await ServiceOver(db, revalidator, alerts).UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Auto", null, stage.WorkflowId, null, Triggers:
            [
                new UpdateAutomationTriggerItem(null, BuiltInTriggerTypes.StateChange,
                    $$"""{"deviceId":"{{stage.OtherDevice}}","canonicalCapabilityKey":"light.isOn","toValue":"true"}"""),
            ]));

        ranDuringTheScan.Should().BeFalse();
        reported.Should().NotContain(change => change is HoldChange.Resumed);
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
        await using var check = Open(stage);
        (await check.StoredAutomationAsync(stage.AutomationId)).HeldFor().Should().Equal(Model);
    }

    [Fact]
    public async Task Removing_the_dead_trigger_starts_the_automation()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        (await RunsAsync(stage)).Should().BeFalse();
        await using var db = Open(stage);

        await ServiceOver(db, Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>())
            .DeleteTriggerAsync(stage.UserId, stage.AutomationId, stage.TriggerId);

        (await RunsAsync(stage)).Should().BeTrue();
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task A_caller_that_gives_up_after_the_commit_still_gets_the_hold_lifted()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        using var caller = new CancellationTokenSource();
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter.When(writer => writer.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(_ => caller.Cancel());
        await using var db = Open(stage);

        await ServiceOver(db, Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>(), auditWriter)
            .DeleteTriggerAsync(stage.UserId, stage.AutomationId, stage.TriggerId, caller.Token);

        caller.IsCancellationRequested.Should().BeTrue();
        (await RunsAsync(stage)).Should().BeTrue();
    }

    [Fact]
    public async Task A_switch_off_that_commits_first_leaves_the_hold_placed_silently()
    {
        var stage = await SeedAsync();
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var toggleDb = ModelFindingSaveScanTests.GatedContext(stage.Database, gate);
        var toggle = Task.Run(() => SwitchOffAsync(toggleDb, stage));
        await gate.ReachedBy(toggle);
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.Database, null);
        var scan = Task.Run(() => ScanBrokenAsync(scanDb, stage));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(stage.Database, scan);

        gate.Release.TrySetResult();
        await toggle;
        var result = await scan;

        result.Changes.Should().BeEmpty();
        await using var check = Open(stage);
        var stored = await check.StoredAutomationAsync(stage.AutomationId);
        stored.IsEnabled.Should().BeFalse();
        stored.HeldFor().Should().Equal(Model);
    }

    [Fact]
    public async Task A_switch_off_that_waits_for_the_hold_keeps_it_and_switches_the_automation_off()
    {
        var stage = await SeedAsync();
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.Database, gate);
        var scan = Task.Run(() => ScanBrokenAsync(scanDb, stage));
        await gate.ReachedBy(scan);
        await using var toggleDb = ModelFindingSaveScanTests.GatedContext(stage.Database, null);
        var toggle = Task.Run(() => SwitchOffAsync(toggleDb, stage));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(stage.Database, toggle);

        gate.Release.TrySetResult();
        var result = await scan;
        await toggle;

        result.Changes.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Stopped>();
        await using var check = Open(stage);
        var stored = await check.StoredAutomationAsync(stage.AutomationId);
        stored.IsEnabled.Should().BeFalse();
        stored.HeldFor().Should().Equal(Model);
    }

    [Fact]
    public async Task Two_settlements_of_different_causes_at_once_report_one_stop_and_keep_both_holds()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await using var held = await AutomationLockProbe.HoldAsync(stage.Database, stage.AutomationId);
        var sweep = Task.Run(() => SweepAsync(stage));
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.Database, null);
        var scan = Task.Run(() => ScanBrokenAsync(scanDb, stage));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(stage.Database, Task.WhenAll(sweep, scan), waiters: 2);

        await held.ReleaseAsync();
        var changes = (await sweep).Concat((await scan).Changes).ToList();

        changes.OfType<HoldChange.Stopped>().Should().ContainSingle();
        changes.OfType<HoldChange.Reworded>().Should().ContainSingle();
        await using var check = Open(stage);
        var stored = await check.StoredAutomationAsync(stage.AutomationId);
        stored.HeldFor().Should().Equal(Model, Removed);
        stored.Holds.Single(hold => hold.Reason == Removed).Detail.Should().Be("Device 'Hall lamp' was removed.");
    }

    private static async Task<Stage> SeedAsync()
    {
        var database = Guid.NewGuid().ToString("n");
        await using var db = await TestDbContextFactory.CreateAsync(database);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var triggerDevice = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var otherDevice = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var automation = await ModelFindingSaveScanTests.SeedBareAutomationAsync(db, userId);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, BuiltInTriggerTypes.StateChange,
            $$"""{"deviceId":"{{triggerDevice}}","canonicalCapabilityKey":"light.isOn"}""", true, Now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return new Stage(database, userId, automation.Id, automation.WorkflowId, trigger.Id, triggerDevice, otherDevice);
    }

    private static ReeveDbContext Open(Stage stage) => TestDbContextFactory.Create(stage.Database, ensureFresh: false);

    private static async Task RemoveTriggerDeviceAsync(Stage stage)
    {
        await using var db = Open(stage);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var device = await db.LogicalDevices.Include(row => row.Sources).SingleAsync(row => row.Id == stage.TriggerDevice);
        await LogicalDeviceRemoval.RemoveRowsAsync(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), device, CancellationToken.None);
        await transaction.CommitAsync();
    }

    private static async Task ReturnTriggerDeviceAsync(Stage stage)
    {
        await using var db = Open(stage);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, stage.TriggerDevice, "ext-back", "Hall lamp", "Light", null,
            DeviceAvailability.Online, Now);
        await db.SaveChangesAsync();
    }

    private static async Task AddErrorAsync(Stage stage)
    {
        await using var db = Open(stage);
        db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), stage.OtherDevice, "automation", stage.AutomationId,
            "trigger:one", "device.capability.missing", "Missing feature.", FindingSeverity.Error, null, Now));
        await db.SaveChangesAsync();
    }

    private static async Task ClearErrorAsync(Stage stage)
    {
        await using var db = Open(stage);
        (await db.DeviceModelFindings.SingleAsync(finding => finding.ClearedAtUtc == null)).Clear(Now);
        await db.SaveChangesAsync();
    }

    private static async Task<IReadOnlyList<HoldChange>> SweepAsync(Stage stage, IAlertRegistry? registry = null)
    {
        await using var db = Open(stage);
        var clock = new TestClock(Now);
        IDeviceModelAlerts alerts = registry is null
            ? Substitute.For<IDeviceModelAlerts>()
            : new DeviceModelAlerts(new EfDeviceModelFindingStore(db), registry, Substitute.For<IAuditWriter>(), clock,
                NullLogger<DeviceModelAlerts>.Instance);
        var devices = DeviceState.Load([], DeviceState.Load([new DeviceRow(stage.TriggerDevice, "Hall lamp", "Light", null, [])]));
        return await new AutomationHoldSweep(db, alerts, new FakeConfigView<DeviceState>(devices), clock).RunAsync(CancellationToken.None);
    }

    private static Task<DeviceModelReconcileResult> ScanBrokenAsync(ReeveDbContext db, Stage stage)
    {
        var reference = new DeviceReference("automation", stage.AutomationId, "trigger:one", stage.OtherDevice, "light.x", null, null,
            DeviceReferenceKind.StateRead);
        var key = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        return new EfDeviceModelFindingStore(db).ReconcileDeviceAsync(stage.OtherDevice, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { key },
                [new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Missing feature.")],
                ScanScope.References)), null, Now, HoldSettling.PlaceAndLift, CancellationToken.None);
    }

    private static async Task SwitchOffAsync(ReeveDbContext db, Stage stage) =>
        await ServiceOver(db, Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>())
            .SetEnabledAsync(stage.UserId, stage.AutomationId, false);

    private static AutomationService ServiceOver(ReeveDbContext db, IDeviceModelRevalidator revalidator, IDeviceModelAlerts alerts,
        IAuditWriter? auditWriter = null) =>
        new(db, WorkflowContextForTests.SharingStoreWith(db), new TestClock(Now), TestTriggerConfigProtector.Instance,
            new TriggerStateConditionRegistry([]), modelRevalidator: revalidator, alerts: alerts,
            auditWriter: auditWriter ?? Substitute.For<IAuditWriter>(), machineRuns: Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>());

    private static async Task<bool> RunsAsync(Stage stage)
    {
        await using var db = Open(stage);
        return await db.Automations.Where(AutomationRun.Rule).AnyAsync(row => row.Id == stage.AutomationId);
    }

    private static async Task<int> ResumedAuditRowsAsync(Stage stage)
    {
        await using var db = Open(stage);
        return await db.AuditEntries.CountAsync(entry => entry.EventType == "automation.resumed");
    }
}
