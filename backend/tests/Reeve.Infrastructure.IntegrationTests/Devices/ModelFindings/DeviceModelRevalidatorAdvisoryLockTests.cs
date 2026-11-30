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
        var first = new EfDeviceModelFindingStore(firstDb).ReconcileDeviceAsync(deviceId, evaluator, null, now, CancellationToken.None);
        var second = new EfDeviceModelFindingStore(secondDb).ReconcileDeviceAsync(deviceId, evaluator, null, now, CancellationToken.None);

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

    private static Task<DeviceModelReconcileResult> ScanAsync(ReeveDbContext db, Guid device, Guid automationId, bool broken, ModelScanKind kind,
        FindingSeverity severity = FindingSeverity.Error)
    {
        var reference = new DeviceReference("automation", automationId, "trigger:one", device, "light.x", null, null, DeviceReferenceKind.StateRead);
        var key = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        return new EfDeviceModelFindingStore(db).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(broken
            ? new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { key },
                [new DeviceModelFindingProposal(reference, "device.capability.missing", severity, "Missing")], ScanScope.References)
            : new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.Complete)),
            null, ResumeNow, CancellationToken.None, kind);
    }

    private static async Task<Automation> StoredAsync(ResumeStage stage)
    {
        await using var check = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        return await check.Automations.AsNoTracking().SingleAsync(item => item.Id == stage.Automation.Id);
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

    [Fact]
    public async Task A_flap_enables_an_untouched_automation_again_with_one_audit_row_and_one_resumed_report()
    {
        await using var stage = await ArrangeAsync(nameof(A_flap_enables_an_untouched_automation_again_with_one_audit_row_and_one_resumed_report));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var disabled = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        disabled.Disabled.Should().ContainSingle().Which.Id.Should().Be(stage.Automation.Id);
        var off = await StoredAsync(stage);
        (off.IsEnabled, off.ModelResumeEligible, off.DisabledReason).Should().Be((false, true, AutomationDisabledReasons.DeviceModel));

        var resumed = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow);
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow);

        resumed.Resumed.Should().ContainSingle().Which.Id.Should().Be(stage.Automation.Id);
        var on = await StoredAsync(stage);
        (on.IsEnabled, on.DisabledReason, on.ModelDisabledAtUtc, on.EnabledBeforeModelDisable, on.ModelResumeEligible)
            .Should().Be((true, null, null, null, false));
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task An_edit_before_the_clear_leaves_the_automation_disabled_with_its_reason_cleared_and_no_resume()
    {
        await using var stage = await ArrangeAsync(nameof(An_edit_before_the_clear_leaves_the_automation_disabled_with_its_reason_cleared_and_no_resume));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await using (var operatorDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null))
        await using (var write = await AutomationRowWrite.BeginAsync(operatorDb, [stage.Automation.Id], CancellationToken.None))
        {
            AutomationModelBlock.ClearResumeMarker(operatorDb, await operatorDb.Automations.SingleAsync(item => item.Id == stage.Automation.Id));
            await operatorDb.SaveChangesAsync();
            await write.CommitAsync(CancellationToken.None);
        }

        var cleared = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow);

        cleared.Resumed.Should().BeEmpty();
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc, stored.ModelResumeEligible).Should().Be((false, null, null, false));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task A_scan_that_no_job_table_row_ran_clears_the_reason_and_never_resumes()
    {
        await using var stage = await ArrangeAsync(nameof(A_scan_that_no_job_table_row_ran_clears_the_reason_and_never_resumes));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);

        var cleared = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.Other);

        cleared.Resumed.Should().BeEmpty();
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc, stored.ModelResumeEligible).Should().Be((false, null, null, false));
    }

    [Fact]
    public async Task A_marked_automation_found_unblocked_with_no_error_cleared_by_the_scan_is_not_resumed()
    {
        await using var stage = await ArrangeAsync(nameof(A_marked_automation_found_unblocked_with_no_error_cleared_by_the_scan_is_not_resumed));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await db.DeviceModelFindings.ExecuteDeleteAsync();

        var outcome = await AutomationModelBlock.ApplyScanAsync(db, [stage.Automation.Id], ResumeNow, ModelScanKind.JobTableRow,
            new Dictionary<Guid, int> { [stage.Automation.Id] = 0 }, CancellationToken.None);

        outcome.Resumed.Should().BeEmpty();
        (await StoredAsync(stage)).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_resume_racing_a_scan_that_raises_a_new_error_on_another_device_ends_disabled_and_still_resumes_later()
    {
        await using var stage = await ArrangeAsync(nameof(A_resume_racing_a_scan_that_raises_a_new_error_on_another_device_ends_disabled_and_still_resumes_later));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await using var holderDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var holder = await holderDb.Database.BeginTransactionAsync();
        await AutomationModelBlock.LockAsync(holderDb, [stage.Automation.Id], CancellationToken.None);
        await using var clearDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var raiseDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var clearPid = await ModelFindingSaveScanTests.PinnedPidAsync(clearDb);
        var raisePid = await ModelFindingSaveScanTests.PinnedPidAsync(raiseDb);
        var clear = Task.Run(() => ScanAsync(clearDb, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow));
        var raise = Task.Run(() => ScanAsync(raiseDb, stage.DeviceB, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow));
        await Task.WhenAll(WaitingOnRowLockAsync(stage.DbName, clearPid), WaitingOnRowLockAsync(stage.DbName, raisePid));

        await holder.CommitAsync();
        await Task.WhenAll(clear, raise);

        var raced = await StoredAsync(stage);
        (raced.IsEnabled, raced.DisabledReason, raced.ModelResumeEligible).Should().Be((false, AutomationDisabledReasons.DeviceModel, true));
        raced.ModelDisabledAtUtc.Should().NotBeNull();

        var later = await ScanAsync(setup, stage.DeviceB, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow);

        later.Resumed.Should().ContainSingle();
        (await StoredAsync(stage)).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task An_operator_write_committed_before_the_resume_takes_the_row_lock_prevents_the_resume()
    {
        await using var stage = await ArrangeAsync(nameof(An_operator_write_committed_before_the_resume_takes_the_row_lock_prevents_the_resume));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await using var operatorDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var write = await AutomationRowWrite.BeginAsync(operatorDb, [stage.Automation.Id], CancellationToken.None);
        (await operatorDb.Automations.SingleAsync(item => item.Id == stage.Automation.Id)).SetDebugMode(true, ResumeNow);
        await operatorDb.SaveChangesAsync();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var scanPid = await ModelFindingSaveScanTests.PinnedPidAsync(scanDb);
        var scan = Task.Run(() => ScanAsync(scanDb, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow));
        await WaitingOnRowLockAsync(stage.DbName, scanPid);

        await write.CommitAsync(CancellationToken.None);
        var result = await scan;

        result.Resumed.Should().BeEmpty();
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.IsDebugMode, stored.DisabledReason, stored.ModelResumeEligible).Should().Be((false, true, null, false));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task An_operator_write_committed_after_the_resume_applies_to_the_enabled_automation()
    {
        await using var stage = await ArrangeAsync(nameof(An_operator_write_committed_after_the_resume_applies_to_the_enabled_automation));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, gate);
        var scan = Task.Run(() => ScanAsync(scanDb, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow));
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

        result.Resumed.Should().ContainSingle();
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.IsDebugMode, stored.DisabledReason, stored.ModelResumeEligible).Should().Be((true, true, null, false));
        (await ResumedAuditRowsAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task A_lost_alert_write_of_a_resumed_automation_is_repaired_by_the_stale_disabled_reconciliation()
    {
        await using var stage = await ArrangeAsync(nameof(A_lost_alert_write_of_a_resumed_automation_is_repaired_by_the_stale_disabled_reconciliation));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var kind = AlertKindCatalog.All["automation.disabled"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = stage.Automation.Id.ToString("D") });
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("disabled", null, null, null, null), ResumeNow));
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow);
        var store = new EfDeviceModelFindingStore(db);
        (await store.ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken.None)).Should().ContainSingle().Which.Should().Be(stage.Automation.Id);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(ResumeNow.AddMinutes(1));

        await new DeviceModelAlerts(store, registry, Substitute.For<IAuditWriter>(), clock, NullLogger<DeviceModelAlerts>.Instance)
            .ReconcileAsync(CancellationToken.None);

        (await store.ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken.None)).Should().BeEmpty();
        (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Active.Should().BeFalse();
    }

    [Fact]
    public async Task A_scan_of_one_device_does_not_resume_an_automation_whose_only_error_was_released_from_another_device()
    {
        await using var stage = await ArrangeAsync(nameof(A_scan_of_one_device_does_not_resume_an_automation_whose_only_error_was_released_from_another_device));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(db, stage.DeviceB, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow, FindingSeverity.Warning);
        await db.DeviceModelFindings.Where(finding => finding.DeviceId == stage.DeviceB).ExecuteDeleteAsync();

        var scan = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow, FindingSeverity.Warning);

        scan.Resumed.Should().BeEmpty("device B's removal cleared the error, not this scan");
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.DisabledReason).Should().Be((false, null));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task A_late_clear_from_a_resume_leaves_the_alert_of_a_newer_disable_active()
    {
        await using var stage = await ArrangeAsync(nameof(A_late_clear_from_a_resume_leaves_the_alert_of_a_newer_disable_active));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var kind = AlertKindCatalog.All["automation.disabled"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = stage.Automation.Id.ToString("D") });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(ResumeNow.AddMinutes(2));
        var alerts = new DeviceModelAlerts(new EfDeviceModelFindingStore(db), registry, Substitute.For<IAuditWriter>(), clock, NullLogger<DeviceModelAlerts>.Instance);
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("disabled again", null, null, null, null), ResumeNow.AddMinutes(1)));

        await alerts.AutomationsResumedAsync([new ResumedAutomation(stage.Automation.Id, "Porch", ResumeNow)], CancellationToken.None);

        (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Active.Should().BeTrue();
    }

    [Fact]
    public async Task An_error_of_another_device_released_during_the_scan_does_not_resume_the_automation()
    {
        await using var stage = await ArrangeAsync(nameof(An_error_of_another_device_released_during_the_scan_does_not_resume_the_automation));
        await using var setup = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await ScanAsync(setup, stage.DeviceB, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await ScanAsync(setup, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow, FindingSeverity.Warning);
        await using var holderDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var holder = await holderDb.Database.BeginTransactionAsync();
        await AutomationModelBlock.LockAsync(holderDb, [stage.Automation.Id], CancellationToken.None);
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var scanPid = await ModelFindingSaveScanTests.PinnedPidAsync(scanDb);
        var scan = Task.Run(() => ScanAsync(scanDb, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow, FindingSeverity.Warning));
        await WaitingOnRowLockAsync(stage.DbName, scanPid);

        await using (var releaseDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null))
            await releaseDb.DeviceModelFindings.Where(finding => finding.DeviceId == stage.DeviceB).ExecuteDeleteAsync();
        await holder.CommitAsync();
        var result = await scan;

        result.Resumed.Should().BeEmpty("the error that went was device B's, not one this scan cleared");
        var stored = await StoredAsync(stage);
        (stored.IsEnabled, stored.DisabledReason).Should().Be((false, null));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task A_resume_reports_the_scan_time_so_the_alert_seen_before_it_is_cleared()
    {
        await using var stage = await ArrangeAsync(nameof(A_resume_reports_the_scan_time_so_the_alert_seen_before_it_is_cleared));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var kind = AlertKindCatalog.All["automation.disabled"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = stage.Automation.Id.ToString("D") });
        await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: true, ModelScanKind.JobTableRow);
        await registry.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error, new AlertPayload("disabled", null, null, null, null), ResumeNow.AddMinutes(-1)));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(ResumeNow.AddMinutes(1));

        var result = await ScanAsync(db, stage.DeviceA, stage.Automation.Id, broken: false, ModelScanKind.JobTableRow);
        await new DeviceModelAlerts(new EfDeviceModelFindingStore(db), registry, Substitute.For<IAuditWriter>(), clock, NullLogger<DeviceModelAlerts>.Instance)
            .AutomationsResumedAsync(result.Resumed, CancellationToken.None);

        result.Resumed.Should().ContainSingle().Which.ResumedAtUtc.Should().Be(ResumeNow);
        (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "automation.disabled")).Active.Should().BeFalse();
    }
}
