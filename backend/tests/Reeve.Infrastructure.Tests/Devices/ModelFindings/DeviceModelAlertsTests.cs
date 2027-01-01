using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class DeviceModelAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private readonly IDeviceModelFindingStore store = Substitute.For<IDeviceModelFindingStore>();
    private readonly IAlertRegistry registry = Substitute.For<IAlertRegistry>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly DeviceModelAlerts sut;

    public DeviceModelAlertsTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        sut = new DeviceModelAlerts(store, registry, audit, clock, NullLogger<DeviceModelAlerts>.Instance);
    }

    private static string DeviceHash(Guid id) => AlertFingerprint.Create(AlertKindCatalog.All["device.dependencies_broken"],
        new Dictionary<string, string?> { ["deviceId"] = id.ToString("D") }).Hash;

    private static DeviceAlertSummary Summary(int objects, bool retired = false, string? replacement = null) =>
        new("Lamp", retired, replacement, objects, objects == 0 ? [] : [new DeviceAlertFinding("automation", Guid.NewGuid(), retired ? "device.replaced" : "device.capability.missing")]);

    [Fact]
    public async Task Open_error_findings_raise_one_error_alert_for_the_device()
    {
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Summary(2));

        await sut.SyncDevicesAsync([DeviceId], CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Hash == DeviceHash(DeviceId)
            && request.Severity == IssueSeverity.Error
            && request.Payload.Message == "2 objects refer to features 'Lamp' no longer has."
            && request.Payload.MetadataJson!.Contains("device.capability.missing")), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await registry.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task A_failed_write_fails_the_reconciliation_after_the_other_alerts_were_written()
    {
        var other = Guid.NewGuid();
        var stopped = Guid.NewGuid();
        store.ReadAlertReconciliationDeviceIdsAsync(Arg.Any<CancellationToken>()).Returns([DeviceId, other]);
        store.ReadStaleDisabledAutomationAlertIdsAsync(Arg.Any<CancellationToken>()).Returns([stopped]);
        registry.ClearAsync(DeviceHash(DeviceId), Now, cancellationToken: Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("down"));

        var reconcile = () => sut.ReconcileAsync(CancellationToken.None);

        (await reconcile.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().ContainSingle();
        await registry.Received(1).ClearAsync(DeviceHash(other), Now, cancellationToken: Arg.Any<CancellationToken>());
        await registry.Received(3).ClearAsync(Arg.Any<string>(), Now, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await sut.Awaiting(alerts => alerts.SyncDevicesAsync([DeviceId], CancellationToken.None)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task No_open_error_clears_the_alert()
    {
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Summary(0));

        await sut.SyncDevicesAsync([DeviceId], CancellationToken.None);

        await registry.Received(1).ClearAsync(DeviceHash(DeviceId), Now, cancellationToken: Arg.Any<CancellationToken>());
        await registry.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task A_removed_device_clears_the_alert()
    {
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns((DeviceAlertSummary?)null);

        await sut.SyncDevicesAsync([DeviceId], CancellationToken.None);

        await registry.Received(1).ClearAsync(DeviceHash(DeviceId), Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_retired_device_with_replaced_findings_raises_and_names_its_replacement()
    {
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Summary(3, retired: true, replacement: "Lamp 2"));

        await sut.SyncDevicesAsync([DeviceId], CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message == "'Lamp' was replaced by 'Lamp 2'; 3 objects still refer to it."), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await registry.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task A_retired_device_whose_replacement_was_removed_says_so()
    {
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Summary(1, retired: true, replacement: null));

        await sut.SyncDevicesAsync([DeviceId], CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message.Contains("replaced by a device that has since been removed")), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_write_does_not_throw_and_the_next_device_is_still_synced()
    {
        var other = Guid.NewGuid();
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Summary(1));
        store.ReadDeviceAlertSummaryAsync(other, Arg.Any<CancellationToken>()).Returns(Summary(0));
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));

        var act = () => sut.SyncDevicesAsync([DeviceId, other], CancellationToken.None);

        await act.Should().NotThrowAsync();
        await registry.Received(1).ClearAsync(DeviceHash(other), Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_clear_of_the_automation_alert_does_not_throw()
    {
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException<bool>(new InvalidOperationException("alert store down")));

        var act = () => sut.AutomationDisabledClearedAsync(Guid.NewGuid(), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Reconciliation_syncs_every_candidate_so_a_stale_alert_is_cleared_and_a_missing_one_raised()
    {
        var withErrors = Guid.NewGuid();
        var stale = Guid.NewGuid();
        store.ReadAlertReconciliationDeviceIdsAsync(Arg.Any<CancellationToken>()).Returns([withErrors, stale]);
        store.ReadDeviceAlertSummaryAsync(withErrors, Arg.Any<CancellationToken>()).Returns(Summary(1));
        store.ReadDeviceAlertSummaryAsync(stale, Arg.Any<CancellationToken>()).Returns((DeviceAlertSummary?)null);

        var examined = await sut.ReconcileAsync(CancellationToken.None);

        examined.Should().Be(2);
        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Hash == DeviceHash(withErrors)), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await registry.Received(1).ClearAsync(DeviceHash(stale), Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_disabled_automation_raises_its_alert_and_writes_an_audit_row_with_the_reason()
    {
        var automationId = Guid.NewGuid();

        await sut.AutomationHoldsChangedAsync([Stopped(AutomationDisabledReasons.DeviceModel, automationId, "Porch")], null, CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message == "Automation 'Porch' is on hold: a device it uses changed."
            && request.Fingerprint.Kind == "automation.disabled"), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "automation.disabled" && entry.EntityId == automationId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_disabled_automation_alert_names_the_device_and_the_missing_feature_when_the_cause_is_known()
    {
        var cause = "Channel 3 (Kitchen light) of device 'Hallway' is no longer declared.";

        await sut.AutomationHoldsChangedAsync([Stopped(AutomationDisabledReasons.DeviceModel, Guid.NewGuid(), "Porch", cause)], null, CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message == "Automation 'Porch' is on hold: Channel 3 (Kitchen light) of device 'Hallway' is no longer declared."), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_disabled_automation_named_like_a_placeholder_keeps_its_name_in_the_alert()
    {
        await sut.AutomationHoldsChangedAsync([Stopped(AutomationDisabledReasons.DeviceModel, Guid.NewGuid(), "{reason} lights")], null,
            CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message == "Automation '{reason} lights' is on hold: a device it uses changed."), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_named_like_a_placeholder_keeps_its_name_in_the_alert()
    {
        store.ReadDeviceAlertSummaryAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Summary(2) with { DeviceName = "{n} lamps" });

        await sut.SyncDevicesAsync([DeviceId], CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message == "2 objects refer to features '{n} lamps' no longer has."), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_audit_row_of_a_disabled_automation_carries_the_cause()
    {
        Reeve.Application.Auditing.AuditEntry? written = null;
        await audit.WriteAsync(Arg.Do<Reeve.Application.Auditing.AuditEntry>(entry => written = entry), Arg.Any<CancellationToken>());

        await sut.AutomationHoldsChangedAsync([Stopped(AutomationDisabledReasons.DeviceModel, Guid.NewGuid(), "Porch", "Device 'Hallway' was replaced by a device of another type.")], null, CancellationToken.None);

        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(written!.Metadata));
        json.RootElement.GetProperty("Detail").GetString().Should().Be("Device 'Hallway' was replaced by a device of another type.");
    }

    [Theory]
    [InlineData(AutomationDisabledReasons.DeviceModel, "a device it uses changed")]
    [InlineData(AutomationDisabledReasons.WorkflowInputsChanged, "its workflow's inputs changed")]
    [InlineData("a stored value from some later version", "something it depends on changed")]
    public async Task A_disabled_automation_alert_reads_as_a_sentence_and_never_shows_the_stored_reason(string reason, string sentence)
    {
        await sut.AutomationHoldsChangedAsync([Stopped(reason, Guid.NewGuid(), "Porch")], null, CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message == $"Automation 'Porch' is on hold: {sentence}."),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_audit_row_of_a_disabled_automation_keeps_the_stored_reason_while_the_alert_says_a_sentence()
    {
        Reeve.Application.Auditing.AuditEntry? written = null;
        await audit.WriteAsync(Arg.Do<Reeve.Application.Auditing.AuditEntry>(entry => written = entry), Arg.Any<CancellationToken>());

        await sut.AutomationHoldsChangedAsync([Stopped(AutomationDisabledReasons.WorkflowInputsChanged, Guid.NewGuid(), "Porch")], null, CancellationToken.None);

        System.Text.Json.JsonSerializer.Serialize(written!.Metadata).Should().Be("{\"Reason\":\"workflow inputs changed\"}");
    }

    [Fact]
    public async Task Reconciliation_clears_the_alert_of_a_deleted_or_re_enabled_automation_and_leaves_a_still_disabled_one()
    {
        var deleted = Guid.NewGuid();
        var reEnabled = Guid.NewGuid();
        var stillDisabled = Guid.NewGuid();
        store.ReadAlertReconciliationDeviceIdsAsync(Arg.Any<CancellationToken>()).Returns([]);
        store.ReadStaleDisabledAutomationAlertIdsAsync(Arg.Any<CancellationToken>()).Returns([deleted, reEnabled]);

        await sut.ReconcileAsync(CancellationToken.None);

        await registry.Received(1).ClearAsync(AutomationHash(deleted), Now, cancellationToken: Arg.Any<CancellationToken>());
        await registry.Received(1).ClearAsync(AutomationHash(reEnabled), Now, cancellationToken: Arg.Any<CancellationToken>());
        await registry.DidNotReceive().ClearAsync(AutomationHash(stillDisabled), Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
        await registry.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Theory]
    [InlineData("enabled by hand")]
    [InlineData("resumed by the host")]
    [InlineData("found by the maintenance pass")]
    public async Task A_disabled_automation_alert_stops_needing_attention_once_the_automation_is_enabled_again(string path)
    {
        var alertStore = new Reeve.Infrastructure.Tests.Plugins.Repairs.InMemoryAlertStore();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now, Now.AddMinutes(1));
        var alerts = new DeviceModelAlerts(store, alertStore, audit, clock, NullLogger<DeviceModelAlerts>.Instance);
        var automationId = Guid.NewGuid();
        store.ReadAlertReconciliationDeviceIdsAsync(Arg.Any<CancellationToken>()).Returns([]);
        store.ReadStaleDisabledAutomationAlertIdsAsync(Arg.Any<CancellationToken>()).Returns([automationId]);
        await alerts.AutomationHoldsChangedAsync([Stopped(AutomationDisabledReasons.DeviceRemoved, automationId, "Porch")], null, CancellationToken.None);

        var reEnable = path switch
        {
            "enabled by hand" => alerts.AutomationDisabledClearedAsync(automationId, CancellationToken.None),
            "resumed by the host" => alerts.AutomationHoldsChangedAsync([Resumed(automationId, "Porch", Now)], null, CancellationToken.None),
            _ => alerts.ReconcileAsync(CancellationToken.None),
        };
        await reEnable;

        var row = alertStore.Rows.Single(item => item.Fingerprint == AutomationHash(automationId));
        row.State.Should().Be(AlertState.Resolved);
        AlertRules.NeedsAttention(row, [], Now.AddMinutes(1)).Should().BeFalse();
    }

    private static string ResumedHash(Guid id) => AlertFingerprint.Create(AlertKindCatalog.All["automation.resumed"],
        new Dictionary<string, string?> { ["automationId"] = id.ToString("D") }).Hash;

    [Fact]
    public async Task A_resumed_automation_raises_an_info_event_marks_it_not_active_at_once_and_closes_its_disabled_alert()
    {
        var automationId = Guid.NewGuid();
        var order = new List<string>();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("raise:" + call.Arg<AlertRaiseRequest>().Fingerprint.Kind); return Task.CompletedTask; });
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("clear:" + call.ArgAt<string>(0)); return Task.FromResult(true); });

        await sut.AutomationHoldsChangedAsync([Resumed(automationId, "Porch", Now.AddMinutes(-1))], null, CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == "automation.resumed"
            && request.Severity == IssueSeverity.Info
            && request.Payload.Message == "Automation 'Porch' runs again: what stopped it is gone."), Arg.Any<int>(), Arg.Any<CancellationToken>());
        order.Should().Equal("raise:automation.resumed", "clear:" + ResumedHash(automationId), "clear:" + AutomationHash(automationId));
        await registry.Received(1).ClearAsync(AutomationHash(automationId), Now, Now.AddMinutes(-1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_store_never_fails_the_resume_and_the_next_automation_is_still_reported()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));

        var act = () => sut.AutomationHoldsChangedAsync([Resumed(first, "Porch", Now), Resumed(second, "Hall", Now)], null, CancellationToken.None);

        await act.Should().NotThrowAsync();
        await registry.Received(1).ClearAsync(AutomationHash(first), Now, Now, Arg.Any<CancellationToken>());
        await registry.Received(1).ClearAsync(AutomationHash(second), Now, Now, Arg.Any<CancellationToken>());
    }

    private static string AutomationHash(Guid id) => AlertFingerprint.Create(AlertKindCatalog.All["automation.disabled"],
        new Dictionary<string, string?> { ["automationId"] = id.ToString("D") }).Hash;

    private static string RehomedHash(Guid id, Guid target) => AlertFingerprint.Create(AlertKindCatalog.All["device.rehomed"],
        new Dictionary<string, string?> { ["deviceId"] = id.ToString("D"), ["targetDeviceId"] = target.ToString("D") }).Hash;

    private const string MeterSentence = "utility meters and dashboard tiles still point at";

    [Fact]
    public async Task A_rehome_raises_a_warning_for_the_device_the_source_left_and_marks_it_not_active_at_once()
    {
        var oldId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var order = new List<string>();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("raise"); return Task.CompletedTask; });
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("clear:" + call.ArgAt<string>(0)); return Task.FromResult(true); });

        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(oldId, "Lamp", targetId, "Lamp (Switch)", false), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Hash == RehomedHash(oldId, targetId)
            && request.Severity == IssueSeverity.Warning), Arg.Any<int>(), Arg.Any<CancellationToken>());
        order.Should().Equal("raise", "clear:" + RehomedHash(oldId, targetId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_message_names_both_devices_and_mentions_meters_and_tiles_only_when_the_device_was_retired(bool retired)
    {
        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "Lamp", Guid.NewGuid(), "Lamp 2", retired), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.Contains("'Lamp'")
            && request.Payload.Message.Contains("'Lamp 2'")
            && request.Payload.Message.Contains("history, channel labels and critical keys are not carried over")
            && request.Payload.Message.Contains(MeterSentence) == retired), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_device_with_the_same_name_is_not_named_a_second_time(bool retired)
    {
        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "Kitchen", Guid.NewGuid(), "Kitchen", retired), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Payload.Message.Split("'Kitchen'").Length == 2 && request.Payload.Message.Contains(MeterSentence) == retired),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_named_like_a_placeholder_is_not_substituted_twice()
    {
        await sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "{replacement}", Guid.NewGuid(), "New", false), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.StartsWith("'{replacement}' reported a different device type and moved to 'New'.")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_write_after_a_rehome_does_not_throw()
    {
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));

        var act = () => sut.DeviceRehomedAsync(new DeviceRehomeAnnouncement(Guid.NewGuid(), "Lamp", Guid.NewGuid(), "Lamp 2", true), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    private static string ExposureHash(Guid id) => AlertFingerprint.Create(AlertKindCatalog.All["device.exposure_changed"],
        new Dictionary<string, string?> { ["deviceId"] = id.ToString("D") }).Hash;

    private static DeviceExposureAnnouncement Exposure(bool numbersLost, params ExposureAnnotationEntry[] entries) =>
        new(DeviceId, "Hall switch", new ExposureAnnotation(entries, true), numbersLost);

    [Fact]
    public async Task A_bridged_device_whose_endpoints_changed_raises_a_warning_and_marks_it_not_active_at_once()
    {
        var order = new List<string>();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("raise"); return Task.CompletedTask; });
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(call => { order.Add("clear:" + call.ArgAt<string>(0)); return Task.FromResult(true); });

        await sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 2, null, ExposureChange.Removed)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Hash == ExposureHash(DeviceId)
            && request.Severity == IssueSeverity.Warning), Arg.Any<int>(), Arg.Any<CancellationToken>());
        order.Should().Equal("raise", "clear:" + ExposureHash(DeviceId));
    }

    [Fact]
    public async Task The_message_counts_only_the_changes_that_break_a_Home_app_routine_and_says_what_they_were()
    {
        await sut.DeviceExposureChangedAsync(Exposure(false,
            new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed), new ExposureAnnotationEntry("switch.channels", 2, null, ExposureChange.Removed),
            new ExposureAnnotationEntry("switch.channels", 3, 4, ExposureChange.ReIdentified), new ExposureAnnotationEntry("switch.channels", 5, null, ExposureChange.ReadOnly),
            new ExposureAnnotationEntry("switch.channels", 6, null, ExposureChange.Added), new ExposureAnnotationEntry("switch.channels", 7, null, ExposureChange.ControllableAgain)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message
            == "'Hall switch' changed 4 Matter endpoints (2 removed, 1 re-identified, 1 read-only); Home-app automations on them may stop working."),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_single_endpoint_is_not_called_endpoints()
    {
        await sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.StartsWith("'Hall switch' changed 1 Matter endpoint (1 removed);")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_that_loses_its_endpoint_numbers_is_told_to_add_itself_again_in_the_Home_app()
    {
        await sut.DeviceExposureChangedAsync(Exposure(true, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.ReIdentified)), CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.EndsWith(
            "Re-add this device in Google Home or Apple Home; room, name and routines are not carried over.")), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_named_like_a_placeholder_is_not_substituted_twice_in_the_exposure_message()
    {
        await sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed)) with { DeviceName = "{n} {summary}" },
            CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.StartsWith("'{n} {summary}' changed 1 Matter endpoint")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_write_after_an_exposure_change_does_not_throw()
    {
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));

        var act = () => sut.DeviceExposureChangedAsync(Exposure(false, new ExposureAnnotationEntry("switch.channels", 1, null, ExposureChange.Removed)), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    private static HoldChange Stopped(string reason, Guid id, string name, string? detail = null) =>
        new HoldChange.Stopped(id, name, Now, [new AutomationHoldFact(reason, detail)]);

    private static HoldChange Resumed(Guid id, string name, DateTimeOffset at) =>
        new HoldChange.Resumed(id, name, at, [AutomationDisabledReasons.DeviceModel]);

    [Fact]
    public async Task A_change_of_the_holds_on_a_stopped_automation_only_rewords_an_open_alert_and_writes_no_audit_row()
    {
        var registry = Substitute.For<IAlertRegistry>();
        var audit = Substitute.For<IAuditWriter>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var sut = new DeviceModelAlerts(Substitute.For<IDeviceModelFindingStore>(), registry, audit, clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelAlerts>.Instance);

        await sut.AutomationHoldsChangedAsync(
            [new HoldChange.Reworded(Guid.NewGuid(), "Porch", Now,
                [new AutomationHoldFact(AutomationDisabledReasons.DeviceRemoved, "Device 'Hall lamp' was removed."),
                 new AutomationHoldFact(AutomationDisabledReasons.DeviceModel, null)])],
            null, CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.OnlyWhileOpen
            && request.Payload.Message == "Automation 'Porch' is on hold: Device 'Hall lamp' was removed; a device it uses changed."),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }
}
