using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelRevalidatorAdvisoryLockTests
{
    [Fact]
    public async Task Enable_lock_is_the_same_transaction_lock_used_by_device_revalidation()
    {
        var dbName = $"{nameof(Enable_lock_is_the_same_transaction_lock_used_by_device_revalidation)}-{Guid.NewGuid():N}";
        await using var firstDb = await TestDbContextFactory.CreateAsync(dbName);
        await using var secondDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        var deviceId = Guid.NewGuid();
        await using var firstTransaction = await firstDb.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireAsync(firstDb, [deviceId], CancellationToken.None);
        await using var secondTransaction = await secondDb.Database.BeginTransactionAsync();
        var lockName = $"device-model-revalidation:{deviceId:D}";

        var acquired = await secondDb.Database.SqlQuery<bool>(
            $"SELECT pg_try_advisory_xact_lock(hashtextextended({lockName}, 0)) AS \"Value\"").SingleAsync();

        acquired.Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_scans_converge_on_one_active_finding()
    {
        var dbName = $"{nameof(Concurrent_scans_converge_on_one_active_finding)}-{Guid.NewGuid():N}";
        Guid deviceId;
        var objectId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var seed = await TestDbContextFactory.CreateAsync(dbName))
        {
            deviceId = Guid.NewGuid();
            var pluginId = Guid.NewGuid();
            seed.SeedPluginInstance(pluginId);
            var source = new DeviceSource(pluginId, $"source-{sourceId:N}", "Light", "test", now);
            seed.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Test", null, source, now));
            await seed.SaveChangesAsync();
        }

        await using var firstDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        await using var secondDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        var reference = new DeviceReference("scene", objectId, "action:one", deviceId, "light.isOn", null, null, DeviceReferenceKind.Write);
        var proposal = new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Missing");
        var evaluatedKey = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluator = (_, _) =>
            Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { evaluatedKey }, [proposal], ScanScope.References));
        var first = new EfDeviceModelFindingStore(firstDb).ReconcileDeviceAsync(deviceId, evaluator, null, now, HoldSettling.PlaceAndLift, CancellationToken.None);
        var second = new EfDeviceModelFindingStore(secondDb).ReconcileDeviceAsync(deviceId, evaluator, null, now, HoldSettling.PlaceAndLift, CancellationToken.None);

        await Task.WhenAll(first, second);
        (await firstDb.DeviceModelFindings.CountAsync(finding => finding.DeviceId == deviceId && finding.ClearedAtUtc == null)).Should().Be(1);
    }

    private static readonly DateTimeOffset ResumeNow = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed record ResumeStage(string DbName, ReeveDbContext Seed, Guid DeviceA, Guid DeviceB, Automation Automation) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Seed.DisposeAsync();
    }

    private static async Task<ResumeStage> ArrangeAsync(string test)
    {
        var dbName = $"{test}-{Guid.NewGuid():N}";
        var seed = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var deviceA = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.isOn");
        var deviceB = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.isOn");
        var automation = await ModelFindingSaveScanTests.SeedBareAutomationAsync(seed, userId);
        return new ResumeStage(dbName, seed, deviceA, deviceB, automation);
    }

    private static Task<DeviceModelReconcileResult> ScanAsync(ReeveDbContext db, Guid device, Guid automationId, bool broken,
        HoldSettling settling = HoldSettling.PlaceAndLift, FindingSeverity severity = FindingSeverity.Error)
    {
        var reference = new DeviceReference("automation", automationId, "trigger:one", device, "light.x", null, null, DeviceReferenceKind.StateRead);
        var key = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        return new EfDeviceModelFindingStore(db).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(broken
            ? new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { key },
                [new DeviceModelFindingProposal(reference, "device.capability.missing", severity, "Missing")], ScanScope.References)
            : new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.Complete)),
            null, ResumeNow, settling, CancellationToken.None);
    }

    private static async Task<Automation> StoredAsync(ResumeStage stage)
    {
        await using var check = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        return await check.Automations.AsNoTracking().Include(item => item.Holds).SingleAsync(item => item.Id == stage.Automation.Id);
    }

    private static async Task<int> ResumedAuditRowsAsync(ResumeStage stage)
    {
        await using var check = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        return await check.AuditEntries.CountAsync(entry => entry.EventType == "automation.resumed");
    }

    private static async Task WaitingOnRowLockAsync(string dbName, int pid)
    {
        await using var observer = ModelFindingSaveScanTests.GatedContext(dbName, null);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await observer.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE pid = {pid} AND locktype IN ('transactionid', 'tuple') AND NOT granted").SingleAsync();
            if (waiting > 0) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("backend never waited on a row lock");
    }

    private static async Task<bool> RunsAsync(ResumeStage stage) => AutomationRun.RunsNow(await StoredAsync(stage));

    private static (DeviceModelAlerts Alerts, EfAlertRegistry Registry, AlertFingerprint Fingerprint) AlertsOver(ReeveDbContext db,
        Guid automationId, DateTimeOffset now)
    {
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["automation.disabled"],
            new Dictionary<string, string?> { ["automationId"] = automationId.ToString("D") });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        return (new DeviceModelAlerts(new EfDeviceModelFindingStore(db), registry, Substitute.For<IAuditWriter>(), clock,
            NullLogger<DeviceModelAlerts>.Instance), registry, fingerprint);
    }

    [Fact]
    public async Task A_flap_holds_and_starts_the_automation_again_with_one_audit_row_and_one_resumed_report()
    {
        await using var stage = await ArrangeAsync(nameof(A_flap_holds_and_starts_the_automation_again_with_one_audit_row_and_one_resumed_report));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var stopped = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true);
        stopped.Changes.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Stopped>();
        var held = await StoredAsync(stage);
        (held.IsEnabled, held.Holds.Count).Should().Be((true, 1));

        var resumed = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false);
        var repeated = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false);

        resumed.Changes.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Resumed>().Which.AtUtc.Should().Be(ResumeNow);
        repeated.Changes.Should().BeEmpty();
        var on = await StoredAsync(stage);
        (on.Holds.Count, on.UpdatedAtUtc).Should().Be((0, ResumeNow));
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task A_switched_off_automation_is_held_silently_and_stays_off_once_the_cause_is_gone()
    {
        await using var stage = await ArrangeAsync(nameof(A_switched_off_automation_is_held_silently_and_stays_off_once_the_cause_is_gone));
        await stage.Seed.ArrangeByHandAsync(() => stage.Seed.Database.ExecuteSqlRawAsync("""UPDATE automation.automations SET "IsEnabled" = FALSE"""));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);

        var raised = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true);
        var held = await StoredAsync(stage);
        var cleared = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false);

        held.Holds.Should().ContainSingle();
        raised.Changes.Should().BeEmpty();
        cleared.Changes.Should().BeEmpty();
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.Holds.Count).Should().Be((false, 0));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task A_scan_that_only_places_never_lifts()
    {
        await using var stage = await ArrangeAsync(nameof(A_scan_that_only_places_never_lifts));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true);

        var cleared = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, HoldSettling.PlaceOnly);

        cleared.Changes.Should().BeEmpty();
        (await StoredAsync(stage)).Holds.Should().ContainSingle();
    }

    [Fact]
    public async Task A_resume_racing_a_scan_that_raises_a_new_error_on_another_device_ends_held_and_still_resumes_later()
    {
        await using var stage = await ArrangeAsync(nameof(A_resume_racing_a_scan_that_raises_a_new_error_on_another_device_ends_held_and_still_resumes_later));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true);
        await using var holderDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var holder = await holderDb.Database.BeginTransactionAsync();
        await AutomationModelBlock.LockAsync(holderDb, [stage.Automation.Id], CancellationToken.None);
        await using var clearDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var raiseDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var clearPid = await ModelFindingSaveScanTests.PinnedPidAsync(clearDb);
        var raisePid = await ModelFindingSaveScanTests.PinnedPidAsync(raiseDb);
        var clear = Task.Run(() => ScanAsync(clearDb, stage.DeviceA, stage.Automation.Id, broken: false));
        var raise = Task.Run(() => ScanAsync(raiseDb, stage.DeviceB, stage.Automation.Id, broken: true));
        await Task.WhenAll(WaitingOnRowLockAsync(stage.DbName, clearPid), WaitingOnRowLockAsync(stage.DbName, raisePid));

        await holder.CommitAsync();
        await Task.WhenAll(clear, raise);

        var raced = await StoredAsync(stage);
        (raced.IsEnabled, raced.Holds.Count).Should().Be((true, 1));

        var later = await ScanAsync(setup, stage.DeviceB, stage.Automation.Id, broken: false);

        later.Changes.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Resumed>();
        (await RunsAsync(stage)).Should().BeTrue();
    }

    [Fact]
    public async Task A_switch_off_committed_before_the_resume_takes_the_row_lock_prevents_the_resume()
    {
        await using var stage = await ArrangeAsync(nameof(A_switch_off_committed_before_the_resume_takes_the_row_lock_prevents_the_resume));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true);
        await using var operatorDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var write = await AutomationRowWrite.BeginAsync(operatorDb, [stage.Automation.Id], CancellationToken.None);
        (await operatorDb.Automations.SingleAsync(item => item.Id == stage.Automation.Id)).SetEnabled(false, ResumeNow);
        await operatorDb.SaveChangesAsync();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var scanPid = await ModelFindingSaveScanTests.PinnedPidAsync(scanDb);
        var scan = Task.Run(() => ScanAsync(scanDb, stage.DeviceA, stage.Automation.Id, broken: false));
        await WaitingOnRowLockAsync(stage.DbName, scanPid);

        await write.CommitAsync(CancellationToken.None);
        var result = await scan;

        result.Changes.Should().BeEmpty();
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.Holds.Count).Should().Be((false, 0));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task An_operator_write_committed_after_the_resume_applies_to_the_running_automation()
    {
        await using var stage = await ArrangeAsync(nameof(An_operator_write_committed_after_the_resume_applies_to_the_running_automation));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, gate);
        var scan = Task.Run(() => ScanAsync(scanDb, stage.DeviceA, stage.Automation.Id, broken: false));
        await gate.ReachedBy(scan);
        await using var operatorDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var operatorPid = await ModelFindingSaveScanTests.PinnedPidAsync(operatorDb);
        var operatorWrite = Task.Run(async () =>
        {
            await using var write = await AutomationRowWrite.BeginAsync(operatorDb, [stage.Automation.Id], CancellationToken.None);
            (await operatorDb.Automations.SingleAsync(item => item.Id == stage.Automation.Id)).SetDebugMode(true, ResumeNow);
            await operatorDb.SaveChangesAsync();
            await write.CommitAsync(CancellationToken.None);
        });
        await WaitingOnRowLockAsync(stage.DbName, operatorPid);

        gate.Release.TrySetResult();
        var result = await scan;
        await operatorWrite;

        result.Changes.Should().ContainSingle().Which.Should().BeOfType<HoldChange.Resumed>();
        var stored = await StoredAsync(stage);
        (AutomationRun.RunsNow(stored), stored.IsDebugMode).Should().Be((true, true));
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task A_lost_alert_write_of_a_resumed_automation_is_repaired_by_the_stale_disabled_reconciliation()
    {
        await using var stage = await ArrangeAsync(nameof(A_lost_alert_write_of_a_resumed_automation_is_repaired_by_the_stale_disabled_reconciliation));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var (alerts, registry, fingerprint) = AlertsOver(db, stage.Automation.Id, ResumeNow.AddMinutes(1));
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true);
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("disabled", null, null, null, null), ResumeNow));
        var store = new EfDeviceModelFindingStore(db);
        (await store.ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken.None)).Should().BeEmpty();
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false);
        (await store.ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken.None)).Should().ContainSingle().Which.Should().Be(stage.Automation.Id);

        await alerts.ReconcileAsync(CancellationToken.None);

        (await store.ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken.None)).Should().BeEmpty();
        (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Active.Should().BeFalse();
    }

    [Fact]
    public async Task A_late_clear_from_a_resume_leaves_the_alert_of_a_newer_disable_active()
    {
        await using var stage = await ArrangeAsync(nameof(A_late_clear_from_a_resume_leaves_the_alert_of_a_newer_disable_active));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var (alerts, registry, fingerprint) = AlertsOver(db, stage.Automation.Id, ResumeNow.AddMinutes(2));
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("disabled again", null, null, null, null), ResumeNow.AddMinutes(1)));

        await alerts.AutomationHoldsChangedAsync([new HoldChange.Resumed(stage.Automation.Id, "Porch", ResumeNow, [AutomationDisabledReasons.DeviceModel])],
            null, CancellationToken.None);

        (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Active.Should().BeTrue();
    }

    [Fact]
    public async Task A_resume_reports_the_scan_time_so_the_alert_seen_before_it_is_cleared()
    {
        await using var stage = await ArrangeAsync(nameof(A_resume_reports_the_scan_time_so_the_alert_seen_before_it_is_cleared));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var (alerts, registry, fingerprint) = AlertsOver(db, stage.Automation.Id, ResumeNow.AddMinutes(1));
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true);
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("disabled", null, null, null, null), ResumeNow.AddMinutes(-1)));

        var result = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false);
        await alerts.AutomationHoldsChangedAsync(result.Changes, null, CancellationToken.None);

        (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Active.Should().BeFalse();
    }
}
