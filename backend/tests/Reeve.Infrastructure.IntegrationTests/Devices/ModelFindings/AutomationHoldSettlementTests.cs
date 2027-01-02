using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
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
        var events = new RecordedEvents();
        await AddErrorAsync(stage);
        await SweepAsync(stage, events);
        await RemoveTriggerDeviceAsync(stage);

        await SweepAsync(stage, events);

        await using var db = Open(stage);
        await events.DeliverAsync(db, Now);
        var message = (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Message;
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
        var findings = Substitute.For<IObjectFindings>();
        findings.SettleAsync(Arg.Any<IReadOnlyCollection<FindingObject>>(), Arg.Any<IReadOnlyCollection<DeviceReference>>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(async Task<IReadOnlyList<FindingObject>> (_) =>
            {
                ranDuringTheScan = await RunsAsync(stage);
                await AddErrorAsync(stage);
                return Array.Empty<FindingObject>();
            });
        var events = new RecordedEvents();
        await using var db = Open(stage);

        await ServiceOver(db, findings, events).UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Auto", null, stage.WorkflowId, null, Triggers:
            [
                new UpdateAutomationTriggerItem(null, BuiltInTriggerTypes.StateChange,
                    $$"""{"deviceId":"{{stage.OtherDevice}}","canonicalCapabilityKey":"light.isOn","toValue":"true"}"""),
            ]));

        ranDuringTheScan.Should().BeFalse();
        events.Of<AutomationHoldsChanged>().SelectMany(happened => happened.Resumed).Should().BeEmpty();
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
        await using var check = Open(stage);
        (await check.StoredAutomationAsync(stage.AutomationId)).HeldFor().Should().Equal(Model);
    }

    [Fact]
    public async Task An_unchanged_save_of_a_held_automation_writes_announces_and_audits_nothing()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        await using var db = Open(stage);
        var before = await db.StoredAutomationAsync(stage.AutomationId);
        var events = new RecordedEvents();
        var audit = Substitute.For<IAuditWriter>();

        await ServiceOver(db, RealFindings(db), events, audit).UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest(before.Name, before.Description, before.WorkflowId, null, FolderId: before.FolderId));

        await using var check = Open(stage);
        (await check.StoredAutomationAsync(stage.AutomationId)).UpdatedAtUtc.Should().Be(before.UpdatedAtUtc);
        events.All.Should().BeEmpty();
        audit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_rename_keeps_the_hold_and_reports_it_so_the_alert_can_name_the_new_name()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        await using var db = Open(stage);
        var events = new RecordedEvents();

        await ServiceOver(db, RealFindings(db), events).UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Renamed", null, stage.WorkflowId, null));

        var reported = events.Of<AutomationHoldsChanged>().Should().ContainSingle().Which;
        reported.AutomationIds.Should().Equal(stage.AutomationId);
        reported.Resumed.Should().BeEmpty();
        await using var check = Open(stage);
        (await check.StoredAutomationAsync(stage.AutomationId)).HeldFor().Should().Equal(Removed);
    }

    [Fact]
    public async Task Removing_the_dead_trigger_starts_the_automation()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        (await RunsAsync(stage)).Should().BeFalse();
        await using var db = Open(stage);

        await ServiceOver(db, RealFindings(db), Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>())
            .DeleteTriggerAsync(stage.UserId, stage.AutomationId, stage.TriggerId);

        (await RunsAsync(stage)).Should().BeTrue();
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task A_caller_that_gives_up_before_the_commit_changes_nothing()
    {
        var stage = await SeedAsync();
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage);
        using var caller = new CancellationTokenSource();
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter.When(writer => writer.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(_ => caller.Cancel());
        await using var db = Open(stage);

        var delete = () => ServiceOver(db, RealFindings(db), Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), auditWriter)
            .DeleteTriggerAsync(stage.UserId, stage.AutomationId, stage.TriggerId, caller.Token);

        await delete.Should().ThrowAsync<OperationCanceledException>();
        await using var check = Open(stage);
        (await check.AutomationTriggers.AnyAsync(trigger => trigger.Id == stage.TriggerId)).Should().BeTrue();
        (await HeldForAsync(stage)).Should().Equal(Removed);
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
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

    [Theory]
    [InlineData(Removed)]
    [InlineData(Model)]
    public async Task A_save_that_fixes_the_cause_starts_the_automation_and_says_it_resumed(string cause)
    {
        var stage = await SeedAsync();
        var events = new RecordedEvents();
        await CauseAsync(stage, cause, events);
        await using var db = Open(stage);

        await SaveTriggersAsync(db, stage, events, Fix(stage, cause));

        (await RunsAsync(stage)).Should().BeTrue();
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
        events.Of<AutomationHoldsChanged>().SelectMany(happened => happened.Resumed).Should().Equal(stage.AutomationId);
        (await OpenDisabledAlertsAsync(stage, events)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Removed)]
    [InlineData(Model)]
    public async Task A_save_a_rename_and_the_switch_keep_a_hold_they_do_not_fix(string cause)
    {
        var stage = await SeedAsync();
        var events = new RecordedEvents();
        await CauseAsync(stage, cause, events);
        var broken = await StoredTriggerAsync(stage);
        var changesSomethingElse = cause == Removed
            ? new UpdateAutomationRequest("Auto", null, stage.WorkflowId, """{"Note":"1"}""")
            : new UpdateAutomationRequest("Auto", null, stage.WorkflowId, null, Triggers:
                [broken, new UpdateAutomationTriggerItem(null, "Cron", """{"cronExpression":"0 12 * * *"}""")]);

        foreach (var change in new Func<AutomationService, Task>[]
                 {
                     service => service.UpdateAutomationAsync(stage.UserId, stage.AutomationId, changesSomethingElse),
                     service => service.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
                         new UpdateAutomationRequest("Renamed", null, stage.WorkflowId, null)),
                     service => service.SetEnabledAsync(stage.UserId, stage.AutomationId, false),
                     service => service.SetEnabledAsync(stage.UserId, stage.AutomationId, true),
                 })
        {
            await using var db = Open(stage);
            await change(ServiceOver(db, RealFindings(db, events), events));

            (await HeldForAsync(stage)).Should().Equal(cause);
        }

        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
        events.Of<AutomationHoldsChanged>().SelectMany(happened => happened.Resumed).Should().BeEmpty();
        (await OpenDisabledAlertsAsync(stage, events)).Should().ContainSingle();
    }

    [Fact]
    public async Task Of_two_causes_a_save_fixes_the_removed_device_and_the_alert_names_the_device_model()
    {
        var stage = await SeedAsync();
        var events = new RecordedEvents();
        await RequireEveryTriggerAsync(stage);
        var second = await AddSecondTriggerAsync(stage, "light.brightness");
        await ScanAsync(stage, stage.OtherDevice, events);
        await RemoveTriggerDeviceAsync(stage);
        await SweepAsync(stage, events);
        (await HeldForAsync(stage)).Should().BeEquivalentTo(Removed, Model);
        await using var db = Open(stage);

        await SaveTriggersAsync(db, stage, events,
            [new UpdateAutomationTriggerItem(second, BuiltInTriggerTypes.StateChange, StateChange(stage.OtherDevice, "light.brightness"))]);

        (await HeldForAsync(stage)).Should().Equal(Model);
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
        await using var check = Open(stage);
        var detail = (await check.AutomationHolds.AsNoTracking().SingleAsync(hold => hold.AutomationId == stage.AutomationId)).Detail;
        (await OpenDisabledAlertsAsync(stage, events)).Should().ContainSingle()
            .Which.Should().EndWith($"{AutomationDisabledReasons.Explain(Model, detail)}.")
            .And.NotContain("was removed");
    }

    [Theory]
    [InlineData(Removed)]
    [InlineData(Model)]
    public async Task A_switched_off_automation_gets_and_loses_a_hold_without_an_alert(string cause)
    {
        var stage = await SeedAsync();
        var events = new RecordedEvents();
        await using (var off = Open(stage))
            await SwitchOffAsync(off, stage);

        await CauseAsync(stage, cause, events);

        (await HeldForAsync(stage)).Should().Equal(cause);
        (await OpenDisabledAlertsAsync(stage, events)).Should().BeEmpty();

        await using var db = Open(stage);
        await SaveTriggersAsync(db, stage, events, Fix(stage, cause));

        (await HeldForAsync(stage)).Should().BeEmpty();
        (await RunsAsync(stage)).Should().BeFalse();
        await using var check = Open(stage);
        (await check.AlertRows.AsNoTracking().CountAsync(row => row.Kind.StartsWith("automation."))).Should().Be(0);
        (await check.AuditEntries.CountAsync(entry => entry.EventType == "automation.disabled"
            || entry.EventType == "automation.resumed")).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_a_held_automation_clears_its_finding_and_its_alert()
    {
        var stage = await SeedAsync();
        var events = new RecordedEvents();
        await CauseAsync(stage, Model, events);
        (await OpenDisabledAlertsAsync(stage, events)).Should().ContainSingle();
        events.Clear();
        await using var db = Open(stage);

        await ServiceOver(db, RealFindings(db, events), events).DeleteAutomationAsync(stage.UserId, stage.AutomationId);

        (await OpenDisabledAlertsAsync(stage, events)).Should().BeEmpty();
        await using var check = Open(stage);
        (await check.DeviceModelFindings.CountAsync(finding => finding.ClearedAtUtc == null)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_of_one_trigger_places_and_lifts_a_hold_like_a_save(bool adds)
    {
        var stage = await SeedAsync();
        var events = new RecordedEvents();
        var broken = StateChange(stage.OtherDevice, "light.brightness");
        await using var db = Open(stage);
        var service = ServiceOver(db, RealFindings(db, events), events);
        var triggerId = stage.TriggerId;

        if (adds)
            triggerId = (await service.AddTriggerAsync(stage.UserId, stage.AutomationId,
                new CreateAutomationTriggerRequest(BuiltInTriggerTypes.StateChange, broken))).Id;
        else
            await service.UpdateTriggerAsync(stage.UserId, stage.AutomationId, triggerId,
                new UpdateAutomationTriggerRequest(BuiltInTriggerTypes.StateChange, broken));

        (await HeldForAsync(stage)).Should().Equal(Model);
        (await OpenDisabledAlertsAsync(stage, events)).Should().ContainSingle();
        events.Clear();

        if (adds)
            await service.DeleteTriggerAsync(stage.UserId, stage.AutomationId, triggerId);
        else
            await service.UpdateTriggerAsync(stage.UserId, stage.AutomationId, triggerId,
                new UpdateAutomationTriggerRequest(BuiltInTriggerTypes.StateChange, StateChange(stage.OtherDevice, "light.isOn")));

        (await RunsAsync(stage)).Should().BeTrue();
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
        events.Of<AutomationHoldsChanged>().SelectMany(happened => happened.Resumed).Should().Equal(stage.AutomationId);
        (await OpenDisabledAlertsAsync(stage, events)).Should().BeEmpty();
    }

    private static string StateChange(Guid device, string key) =>
        $$"""{"deviceId":"{{device}}","canonicalCapabilityKey":"{{key}}","toValue":"true"}""";

    private static UpdateAutomationTriggerItem[] Fix(Stage stage, string cause) =>
        [new(cause == Model ? stage.TriggerId : null, BuiltInTriggerTypes.StateChange, StateChange(stage.OtherDevice, "light.isOn"))];

    private static async Task CauseAsync(Stage stage, string cause, RecordedEvents events)
    {
        if (cause == Removed)
        {
            await RemoveTriggerDeviceAsync(stage);
            await SweepAsync(stage, events);
        }
        else
        {
            await using (var db = Open(stage))
            {
                (await db.AutomationTriggers.SingleAsync(trigger => trigger.Id == stage.TriggerId))
                    .Update(BuiltInTriggerTypes.StateChange, StateChange(stage.TriggerDevice, "light.brightness"));
                await db.SaveChangesAsync();
            }

            await ScanAsync(stage, stage.TriggerDevice, events);
        }

        (await HeldForAsync(stage)).Should().Equal(cause);
    }

    private static async Task ScanAsync(Stage stage, Guid device, RecordedEvents events)
    {
        await using var db = Open(stage);
        await new DeviceModelRevalidator(new EfDeviceModelFindingStore(db, events), [new AutomationTriggerReferenceSource(db)], new TestClock(Now))
            .RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, CancellationToken.None);
    }

    private static async Task RequireEveryTriggerAsync(Stage stage)
    {
        await using var db = Open(stage);
        await db.Automations.Where(automation => automation.Id == stage.AutomationId).ExecuteUpdateAsync(set =>
            set.SetProperty(automation => automation.TriggerMatchMode, AutomationTriggerMatchMode.All));
    }

    private static async Task<Guid> AddSecondTriggerAsync(Stage stage, string key)
    {
        await using var db = Open(stage);
        var trigger = new AutomationTrigger(Guid.NewGuid(), stage.AutomationId, BuiltInTriggerTypes.StateChange,
            StateChange(stage.OtherDevice, key), true, Now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return trigger.Id;
    }

    private static async Task<UpdateAutomationTriggerItem> StoredTriggerAsync(Stage stage)
    {
        await using var db = Open(stage);
        var trigger = await db.AutomationTriggers.AsNoTracking().SingleAsync(row => row.Id == stage.TriggerId);
        return new UpdateAutomationTriggerItem(trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson);
    }

    private static async Task SaveTriggersAsync(ReeveDbContext db, Stage stage, RecordedEvents events,
        UpdateAutomationTriggerItem[] triggers) =>
        await ServiceOver(db, RealFindings(db, events), events).UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Auto", null, stage.WorkflowId, null, Triggers: triggers));

    private static async Task<IReadOnlyList<string>> HeldForAsync(Stage stage)
    {
        await using var db = Open(stage);
        return [.. (await db.StoredAutomationAsync(stage.AutomationId)).HeldFor()];
    }

    private static async Task<List<string>> OpenDisabledAlertsAsync(Stage stage, RecordedEvents events)
    {
        await using var db = Open(stage);
        await events.DeliverAsync(db, Now);
        return await db.AlertRows.AsNoTracking()
            .Where(row => row.Kind == "automation.disabled" && row.State == AlertState.Open)
            .Select(row => row.Message).ToListAsync();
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
            $$"""{"deviceId":"{{triggerDevice}}","canonicalCapabilityKey":"light.isOn","toValue":"true"}""", true, Now);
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

    private static async Task<IReadOnlyList<HoldChange>> SweepAsync(Stage stage, RecordedEvents? events = null)
    {
        await using var db = Open(stage);
        var clock = new TestClock(Now);
        var devices = DeviceState.Load([], DeviceState.Load([new DeviceRow(stage.TriggerDevice, "Hall lamp", "Light", null, [])]));
        return await new AutomationHoldSweep(db, events ?? new RecordedEvents(), new FakeConfigView<DeviceState>(devices), clock)
            .RunAsync(CancellationToken.None);
    }

    private static Task<DeviceModelReconcileResult> ScanBrokenAsync(ReeveDbContext db, Stage stage)
    {
        var reference = new DeviceReference("automation", stage.AutomationId, "trigger:one", stage.OtherDevice, "light.x", null, null,
            DeviceReferenceKind.StateRead);
        var key = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        return new EfDeviceModelFindingStore(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()).ReconcileDeviceAsync(stage.OtherDevice, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { key },
                [new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Missing feature.")],
                ScanScope.References)), null, Now, HoldSettling.PlaceAndLift, CancellationToken.None);
    }

    private static async Task SwitchOffAsync(ReeveDbContext db, Stage stage) =>
        await ServiceOver(db, RealFindings(db), Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>())
            .SetEnabledAsync(stage.UserId, stage.AutomationId, false);

    private static IObjectFindings RealFindings(ReeveDbContext db, Reeve.Infrastructure.BusinessEvents.IBusinessEvents? events = null) =>
        new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, events ?? Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());

    private static AutomationService ServiceOver(ReeveDbContext db, IObjectFindings findings,
        Reeve.Infrastructure.BusinessEvents.IBusinessEvents events,
        IAuditWriter? auditWriter = null) =>
        new(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), new TestClock(Now), TestTriggerConfigProtector.Instance,
            new TriggerStateConditionRegistry([]), findings: findings, events: events,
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
