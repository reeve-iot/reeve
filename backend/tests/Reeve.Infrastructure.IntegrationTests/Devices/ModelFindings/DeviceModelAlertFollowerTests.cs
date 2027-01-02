using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelAlertFollowerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_unchanged_alert_is_not_written_again()
    {
        var database = await NewDatabaseAsync(nameof(An_unchanged_alert_is_not_written_again));
        await using var db = Open(database);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        db.DeviceModelFindings.Add(Error(device, Guid.NewGuid()));
        await db.SaveChangesAsync();
        FindingsChanged[] changed = [new([device])];
        await RecordedEvents.DeliverAsync(db, changed, Now);

        await RecordedEvents.DeliverAsync(db, changed, Now.AddHours(1));

        (await db.AlertRows.AsNoTracking().SingleAsync()).LastSeenAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task A_device_that_loses_its_last_error_finding_loses_its_alert()
    {
        var database = await NewDatabaseAsync(nameof(A_device_that_loses_its_last_error_finding_loses_its_alert));
        await using var db = Open(database);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var finding = Error(device, Guid.NewGuid());
        db.DeviceModelFindings.Add(finding);
        await db.SaveChangesAsync();
        FindingsChanged[] changed = [new([device])];
        await RecordedEvents.DeliverAsync(db, changed, Now);
        (await AlertActiveAsync(db, "device.dependencies_broken")).Should().BeTrue();

        (await db.DeviceModelFindings.SingleAsync()).Clear(Now);
        await db.SaveChangesAsync();
        await RecordedEvents.DeliverAsync(db, changed, Now.AddMinutes(1));

        (await AlertActiveAsync(db, "device.dependencies_broken")).Should().BeFalse();
    }

    [Fact]
    public async Task A_held_automation_that_is_switched_off_loses_its_alert()
    {
        var database = await NewDatabaseAsync(nameof(A_held_automation_that_is_switched_off_loses_its_alert));
        await using var db = Open(database);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var automation = await ModelFindingSaveScanTests.SeedBareAutomationAsync(db, userId);
        db.AutomationHolds.Add(new AutomationHold(automation.Id, AutomationDisabledReasons.DeviceModel, "Missing", Now));
        await db.SaveChangesAsync();
        AutomationHoldsChanged[] changed = [new([automation.Id], [], Now)];
        await RecordedEvents.DeliverAsync(db, changed, Now);
        (await AlertActiveAsync(db, "automation.disabled")).Should().BeTrue();

        (await db.Automations.SingleAsync(item => item.Id == automation.Id)).SetEnabled(false, Now);
        await db.SaveChangesAsync();
        await RecordedEvents.DeliverAsync(db, changed, Now.AddMinutes(1));

        (await AlertActiveAsync(db, "automation.disabled")).Should().BeFalse();
    }

    [Fact]
    public async Task Settling_objects_writes_the_findings_of_all_of_them_and_clears_those_without_a_reference()
    {
        var database = await NewDatabaseAsync(nameof(Settling_objects_writes_the_findings_of_all_of_them_and_clears_those_without_a_reference));
        await using var db = Open(database);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var left = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var first = new FindingObject("scene", Guid.NewGuid());
        var second = new FindingObject("scene", Guid.NewGuid());
        var gone = new FindingObject("scene", Guid.NewGuid());
        db.DeviceModelFindings.Add(Error(left, gone.ObjectId, "scene"));
        await db.SaveChangesAsync();
        var events = new RecordedEvents();
        DeviceReference Missing(FindingObject item) =>
            new(item.ObjectType, item.ObjectId, "action:one", device, "light.brightness", null, null, DeviceReferenceKind.Write);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await new ObjectFindings(db, events).SettleAsync([first, second, gone], [Missing(first), Missing(second)], Now,
                CancellationToken.None);
            await transaction.CommitAsync();
        }

        var open = await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null).ToListAsync();
        open.Select(finding => (finding.DeviceId, finding.ObjectId)).Should().BeEquivalentTo([(device, first.ObjectId), (device, second.ObjectId)]);
        events.Of<FindingsChanged>().Should().ContainSingle().Which.DeviceIds.Should().BeEquivalentTo([device, left]);
    }

    [Theory]
    [InlineData("light.brightness", "light.isOn", false)]
    [InlineData("light.isOn", "light.brightness", true)]
    public async Task A_save_and_a_device_scan_at_once_leave_the_findings_of_the_saved_object(string before, string saved, bool broken)
    {
        var database = await NewDatabaseAsync($"{nameof(A_save_and_a_device_scan_at_once_leave_the_findings_of_the_saved_object)}-{broken}");
        await using var seed = Open(database);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.isOn");
        var (_, automation, trigger) = await ModelFindingSaveScanTests.SeedAutomationAsync(seed, userId, device, before);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(database, gate);
        var scan = Task.Run(() => Revalidator(scanDb).RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, CancellationToken.None));
        await gate.ReachedBy(scan);
        trigger.Update("StateChange", System.Text.Json.JsonSerializer.Serialize(new { deviceId = device, canonicalCapabilityKey = saved }));
        await seed.SaveChangesAsync();
        await using var saveDb = ModelFindingSaveScanTests.GatedContext(database, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(saveDb);
        var save = Task.Run(() => ModelFindingSaveScanTests.SettleSavedAsync(saveDb, automation.Id));
        await ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(database, pid);

        gate.Release.TrySetResult();
        await scan;
        await save;

        await using var check = Open(database);
        (await check.DeviceModelFindings.AsNoTracking().CountAsync(finding => finding.ClearedAtUtc == null)).Should().Be(broken ? 1 : 0);
    }

    [Theory]
    [InlineData(AutomationDisabledReasons.DeviceModel, "a device it uses changed")]
    [InlineData(AutomationDisabledReasons.WorkflowInputsChanged, "its workflow's inputs changed")]
    [InlineData("a stored value from some later version", "something it depends on changed")]
    public async Task The_alert_of_a_held_automation_reads_as_a_sentence_and_keeps_a_name_that_looks_like_a_placeholder(
        string reason, string sentence)
    {
        var database = await NewDatabaseAsync($"held-alert-sentence-{sentence.Length}");
        await using var db = Open(database);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var automation = await ModelFindingSaveScanTests.SeedBareAutomationAsync(db, userId);
        await db.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"Name\" = '{{reason}} lights'");
        db.AutomationHolds.Add(new AutomationHold(automation.Id, reason, null, Now));
        await db.SaveChangesAsync();

        await RecordedEvents.DeliverAsync(db, [new AutomationHoldsChanged([automation.Id], [], Now)], Now);

        (await db.AlertRows.AsNoTracking().SingleAsync()).Message.Should().Be($"Automation '{{reason}} lights' is on hold: {sentence}.");
    }

    [Fact]
    public async Task A_resumed_automation_raises_an_event_alert_that_is_not_active_and_closes_the_alert_of_the_hold()
    {
        var database = await NewDatabaseAsync("resumed-alert");
        await using var db = Open(database);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var automation = await ModelFindingSaveScanTests.SeedBareAutomationAsync(db, userId);
        var hold = new AutomationHold(automation.Id, AutomationDisabledReasons.DeviceModel, null, Now);
        db.AutomationHolds.Add(hold);
        await db.SaveChangesAsync();
        await RecordedEvents.DeliverAsync(db, [new AutomationHoldsChanged([automation.Id], [], Now)], Now);
        await db.AutomationHolds.ExecuteDeleteAsync();

        await RecordedEvents.DeliverAsync(db, [new AutomationHoldsChanged([automation.Id], [automation.Id], Now)], Now.AddMinutes(1));

        var alerts = await db.AlertRows.AsNoTracking().ToListAsync();
        alerts.Select(row => (row.Kind, row.Active)).Should().BeEquivalentTo([("automation.disabled", false), ("automation.resumed", false)]);
    }

    [Fact]
    public async Task A_late_report_of_a_resume_is_dropped_while_the_automation_is_held_again()
    {
        var database = await NewDatabaseAsync("late-resume");
        await using var db = Open(database);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var automation = await ModelFindingSaveScanTests.SeedBareAutomationAsync(db, userId);
        db.AutomationHolds.Add(new AutomationHold(automation.Id, AutomationDisabledReasons.DeviceModel, null, Now));
        await db.SaveChangesAsync();

        await RecordedEvents.DeliverAsync(db, [new AutomationHoldsChanged([automation.Id], [automation.Id], Now)], Now);

        (await db.AlertRows.AsNoTracking().Select(row => row.Kind).ToListAsync()).Should().Equal("automation.disabled");
    }

    [Fact]
    public async Task The_alert_of_a_retired_device_without_its_replacement_says_so_and_keeps_a_name_that_looks_like_a_placeholder()
    {
        var database = await NewDatabaseAsync("retired-alert");
        await using var db = Open(database);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE core.logical_devices SET \"FriendlyName\" = '{{n}} lamps', retired_at_utc = now()");
        db.DeviceModelFindings.Add(Error(device, Guid.NewGuid()));
        await db.SaveChangesAsync();

        await RecordedEvents.DeliverAsync(db, [new FindingsChanged([device])], Now);

        (await db.AlertRows.AsNoTracking().SingleAsync()).Message.Should()
            .Contain("{n} lamps").And.Contain("a device that has since been removed");
    }

    [Fact]
    public async Task A_device_with_only_warnings_has_no_alert()
    {
        var database = await NewDatabaseAsync("warnings-alert");
        await using var db = Open(database);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), device, "scene", Guid.NewGuid(), "action:one",
            "device.capability.missing", "Missing.", FindingSeverity.Warning, null, Now));
        await db.SaveChangesAsync();

        await RecordedEvents.DeliverAsync(db, [new FindingsChanged([device])], Now);

        (await db.AlertRows.AsNoTracking().CountAsync()).Should().Be(0);
    }

    private static DeviceModelRevalidator Revalidator(ReeveDbContext db) =>
        new(new EfDeviceModelFindingStore(db, new RecordedEvents()), [new AutomationTriggerReferenceSource(db)], new TestClock(Now));

    private static async Task<string> NewDatabaseAsync(string test)
    {
        var database = $"{test}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(database);
        return database;
    }

    private static ReeveDbContext Open(string database) => TestDbContextFactory.Create(database, ensureFresh: false);

    private static DeviceModelFinding Error(Guid device, Guid objectId, string objectType = "automation") =>
        new(Guid.NewGuid(), device, objectType, objectId, "trigger:one", "device.capability.missing", "Missing.",
            FindingSeverity.Error, null, Now);

    private static Task<bool> AlertActiveAsync(ReeveDbContext db, string kind) =>
        db.AlertRows.AsNoTracking().Where(row => row.Kind == kind).Select(row => row.Active).SingleAsync();
}
