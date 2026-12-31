using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelFindings;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelFindingStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Retired_store_snapshot_replaces_open_finding_with_device_replaced()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Retired_store_snapshot_replaces_open_finding_with_device_replaced)}-{Guid.NewGuid():N}");
        var device = MakeDevice(Guid.NewGuid());
        var source = device.Sources.Single();
        var rehome = LogicalDevice.RehomeSource(device, source.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));
        db.SeedPluginInstance(source.PluginInstanceId);
        db.LogicalDevices.AddRange(rehome.From, rehome.Target);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Retired reference workflow", null, "{}", null, null, true, creatorId, Now);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Retired reference", null, workflow.Id, null, true, true, creatorId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var reference = new DeviceReference("automation", automation.Id, "trigger:one", device.Id, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var referenceKey = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        var store = new EfDeviceModelFindingStore(db);
        var old = new DeviceModelFindingProposal(reference, "device.channel.renumbered", FindingSeverity.Error, "Channel moved.");
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(
            new HashSet<DeviceModelReferenceKey> { referenceKey }, [old], ScanScope.References)), null, Now.AddMinutes(2), HoldSettling.PlaceAndLift, CancellationToken.None);

        DeviceRetirement? retirement = null;
        await store.ReconcileDeviceAsync(device.Id, (input, _) =>
        {
            retirement = input.Retired;
            var finding = new DeviceModelFindingProposal(reference, "device.replaced", FindingSeverity.Error, "Replaced by Switch.");
            return Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { referenceKey }, [finding], ScanScope.Complete));
        }, null, Now.AddMinutes(3), HoldSettling.PlaceAndLift, CancellationToken.None);

        retirement.Should().NotBeNull();
        retirement!.ReplacementExists.Should().BeTrue();
        (await db.DeviceModelFindings.SingleAsync(finding => finding.DeviceId == device.Id && finding.ClearedAtUtc == null)).Code
            .Should().Be("device.replaced");
        var held = await db.StoredAutomationAsync(automation.Id);
        held.IsEnabled.Should().BeTrue();
        held.Holds.Should().ContainSingle().Which.PlacedAtUtc.Should().Be(Now.AddMinutes(2));

        var returned = LogicalDevice.RehomeSource(rehome.Target, source.Id, "Light", rehome.From, Guid.NewGuid(), Now.AddMinutes(4));
        await db.SaveChangesAsync();
        await store.ReconcileDeviceAsync(device.Id, (input, _) =>
        {
            input.Retired.Should().BeNull();
            return Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.Complete));
        }, null, Now.AddMinutes(5), HoldSettling.PlaceAndLift, CancellationToken.None);
        returned.Target.Should().BeSameAs(device);
        device.IsRetired.Should().BeFalse();
        (await db.DeviceModelFindings.CountAsync(finding => finding.DeviceId == device.Id && finding.ClearedAtUtc == null)).Should().Be(0);
        AutomationRun.RunsNow(await db.StoredAutomationAsync(automation.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Alert_summary_of_a_retired_sourceless_device_carries_its_replaced_errors_and_replacement()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Alert_summary_of_a_retired_sourceless_device_carries_its_replaced_errors_and_replacement)}-{Guid.NewGuid():N}");
        var device = MakeDevice(Guid.NewGuid());
        var source = device.Sources.Single();
        var rehome = LogicalDevice.RehomeSource(device, source.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));
        db.SeedPluginInstance(source.PluginInstanceId);
        db.LogicalDevices.AddRange(rehome.From, rehome.Target);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Retired reference workflow", null, "{}", null, null, true, creatorId, Now);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Retired reference", null, workflow.Id, null, true, true, creatorId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var reference = new DeviceReference("automation", automation.Id, "trigger:one", rehome.From.Id, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var store = new EfDeviceModelFindingStore(db);
        var finding = new DeviceModelFindingProposal(reference, "device.replaced", FindingSeverity.Error, "Replaced by Switch.");
        await store.ReconcileDeviceAsync(rehome.From.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(
            new HashSet<DeviceModelReferenceKey>(), [finding], ScanScope.Complete)), null, Now.AddMinutes(2), HoldSettling.PlaceAndLift, CancellationToken.None);

        var summary = await store.ReadDeviceAlertSummaryAsync(rehome.From.Id, CancellationToken.None);

        summary.Should().NotBeNull();
        summary!.IsRetired.Should().BeTrue();
        summary.ReplacementName.Should().Be(rehome.Target.FriendlyName);
        summary.OpenErrorObjectCount.Should().Be(1);
        summary.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        (await store.ReadAlertReconciliationDeviceIdsAsync(CancellationToken.None)).Should().Contain(rehome.From.Id);
        (await store.ReadDeviceAlertSummaryAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Stale_disabled_automation_alerts_are_those_of_a_deleted_or_unheld_automation_that_are_still_active()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Stale_disabled_automation_alerts_are_those_of_a_deleted_or_unheld_automation_that_are_still_active)}-{Guid.NewGuid():N}");
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Alert workflow", null, "{}", null, null, true, creatorId, Now);
        await db.SeedWorkflowAsync(workflow);
        var reasonless = new Automation(Guid.NewGuid(), "Re-enabled", null, workflow.Id, null, true, true, creatorId, Now);
        var stillDisabled = new Automation(Guid.NewGuid(), "Still disabled", null, workflow.Id, null, true, true, creatorId, Now);
        var clearedAlertAutomation = new Automation(Guid.NewGuid(), "Cleared alert", null, workflow.Id, null, true, true, creatorId, Now);
        db.Automations.AddRange(reasonless, stillDisabled, clearedAlertAutomation);
        db.AutomationHolds.Add(new AutomationHold(stillDisabled.Id, AutomationDisabledReasons.WorkflowInputsChanged, null, Now));
        await db.SaveChangesAsync();
        var deleted = Guid.NewGuid();
        var registry = new Reeve.Infrastructure.Alerts.EfAlertRegistry(db, Substitute.For<Reeve.Application.Alerts.IAlertChangeNotifier>());
        var kind = Reeve.Domain.Alerts.AlertKindCatalog.All["automation.disabled"];
        foreach (var id in new[] { deleted, reasonless.Id, stillDisabled.Id, clearedAlertAutomation.Id })
        {
            var fingerprint = Reeve.Domain.Alerts.AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = id.ToString("D") });
            await registry.RaiseAsync(new Reeve.Application.Alerts.AlertRaiseRequest(fingerprint, IssueSeverity.Error,
                new Reeve.Domain.Alerts.AlertPayload("disabled", null, null, null, null), Now));
        }
        var cleared = Reeve.Domain.Alerts.AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = clearedAlertAutomation.Id.ToString("D") });
        await registry.ClearAsync(cleared.Hash, Now.AddMinutes(1));
        var store = new EfDeviceModelFindingStore(db);

        var stale = await store.ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken.None);

        stale.Should().BeEquivalentTo(new[] { deleted, reasonless.Id });
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task Malformed_delta_payload_is_skipped_and_other_findings_are_still_raised(string malformedDeltas)
    {
        await AssertMalformedDeltaMapIsSkippedAsync(malformedDeltas);
    }

    [Fact]
    public async Task Duplicate_channel_delta_key_is_skipped_and_other_findings_are_still_raised()
    {
        var duplicate = new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
            "switch.channels", 2, 5);
        var deltas = JsonSerializer.Serialize(new[] { duplicate, duplicate }, CapabilityDescriptorSerialization.Options);

        await AssertMalformedDeltaMapIsSkippedAsync(deltas);
    }

    private static async Task AssertMalformedDeltaMapIsSkippedAsync(string malformedDeltas)
    {
        var dbName = $"{nameof(Malformed_delta_payload_is_skipped_and_other_findings_are_still_raised)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var device = MakeDevice(Guid.NewGuid());
        db.SeedPluginInstance(device.Sources.Single().PluginInstanceId);
        db.LogicalDevices.Add(device);
        var eventId = Guid.NewGuid();
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, device.Id, device.Sources.Single().Id,
            "capabilities-changed", "Breaking", null, null, malformedDeltas, Now));
        await db.SaveChangesAsync();

        var reference = new DeviceReference("scene", Guid.NewGuid(), "action:other", device.Id,
            "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var referenceKey = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        var proposal = new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Missing.");
        var logger = Substitute.For<ILogger<EfDeviceModelFindingStore>>();
        IReadOnlyDictionary<ChannelRenumberKey, int?>? observedMap = null;
        var store = new EfDeviceModelFindingStore(db, logger);

        await store.ReconcileDeviceAsync(device.Id, (input, _) =>
        {
            observedMap = input.Renumbered;
            return Task.FromResult(new DeviceModelFindingEvaluation(
                new HashSet<DeviceModelReferenceKey> { referenceKey }, [proposal], ScanScope.References));
        }, eventId, Now, HoldSettling.PlaceAndLift, CancellationToken.None);

        observedMap.Should().NotBeNull();
        observedMap!.Should().BeEmpty();
        (await db.DeviceModelFindings.AsNoTracking().SingleAsync(finding => finding.DeviceId == device.Id && finding.ClearedAtUtc == null))
            .Code.Should().Be("device.capability.missing");
        logger.ReceivedWithAnyArgs().LogWarning("");
    }

    [Fact]
    public async Task Active_findings_are_unique_per_device_object_reference_and_code()
    {
        var dbName = $"{nameof(Active_findings_are_unique_per_device_object_reference_and_code)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var deviceId = await SeedDeviceAsync(db);
        var objectId = Guid.NewGuid();
        var one = Finding(deviceId, objectId);
        db.DeviceModelFindings.Add(one);
        await db.SaveChangesAsync();

        db.DeviceModelFindings.Add(Finding(deviceId, objectId));
        var act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Error_findings_hold_a_switched_off_automation_and_clearing_never_switches_it_on()
    {
        var dbName = $"{nameof(Error_findings_hold_a_switched_off_automation_and_clearing_never_switches_it_on)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var device = MakeDevice(Guid.NewGuid());
        db.SeedPluginInstance(device.Sources.Single().PluginInstanceId);
        db.LogicalDevices.Add(device);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Automation workflow", null, "{}", null, null, true, creatorId, Now);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Operator disabled", null, workflow.Id, null, false, false, creatorId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var reference = new DeviceReference("automation", automation.Id, "trigger:one", device.Id, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var proposal = new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Missing");
        var store = new EfDeviceModelFindingStore(db);

        var evaluatedReference = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { evaluatedReference }, [proposal], ScanScope.References)),
            null, Now, HoldSettling.PlaceAndLift, CancellationToken.None);
        var held = await db.StoredAutomationAsync(automation.Id);
        held.IsEnabled.Should().BeFalse();
        held.Holds.Should().ContainSingle().Which.PlacedAtUtc.Should().Be(Now);

        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.Complete)),
            null, Now.AddMinutes(1), HoldSettling.PlaceAndLift, CancellationToken.None);

        var released = await db.StoredAutomationAsync(automation.Id);
        (released.IsEnabled, released.Holds.Count).Should().Be((false, 0));
    }

    [Fact]
    public async Task Renumbered_finding_survives_later_scan_that_only_sees_a_missing_channel()
    {
        var dbName = $"{nameof(Renumbered_finding_survives_later_scan_that_only_sees_a_missing_channel)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var device = MakeDevice(Guid.NewGuid());
        db.SeedPluginInstance(device.Sources.Single().PluginInstanceId);
        db.LogicalDevices.Add(device);
        var eventId = Guid.NewGuid();
        var eventDeltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
                "switch.channels", 2, 5),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, device.Id, device.Sources.Single().Id,
            "capabilities-changed", "Breaking", null, null, eventDeltas, Now));
        await db.SaveChangesAsync();

        var reference = new DeviceReference("scene", Guid.NewGuid(), "action:one", device.Id,
            "switch.channels[2].isOn", null, null, DeviceReferenceKind.Write);
        var referenceKey = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        var store = new EfDeviceModelFindingStore(db);
        var observedMap = new Dictionary<ChannelRenumberKey, int?>();
        await store.ReconcileDeviceAsync(device.Id, (input, _) =>
        {
            observedMap = input.Renumbered.ToDictionary(item => item.Key, item => item.Value);
            var proposal = new DeviceModelFindingProposal(reference, "device.channel.renumbered", FindingSeverity.Error, "Moved to 5.");
            return Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { referenceKey }, [proposal], ScanScope.References));
        }, eventId, Now, HoldSettling.PlaceAndLift, CancellationToken.None);
        observedMap.Should().ContainKey(new ChannelRenumberKey("switch.channels", 2));
        observedMap[new ChannelRenumberKey("switch.channels", 2)].Should().Be(5);

        var missingProposal = new DeviceModelFindingProposal(reference, "device.channel.missing", FindingSeverity.Error, "Missing.");
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(
            new HashSet<DeviceModelReferenceKey> { referenceKey }, [missingProposal], ScanScope.References)), null, Now.AddMinutes(1), HoldSettling.PlaceAndLift, CancellationToken.None);

        var open = await db.DeviceModelFindings.SingleAsync(item => item.DeviceId == device.Id && item.ClearedAtUtc == null);
        open.Code.Should().Be("device.channel.renumbered");
        open.ModelEventId.Should().Be(eventId);
    }

    [Fact]
    public async Task Renumbered_finding_does_not_stick_when_a_different_blocking_reason_is_found()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Renumbered_finding_does_not_stick_when_a_different_blocking_reason_is_found)}-{Guid.NewGuid():N}");
        var device = MakeDevice(Guid.NewGuid());
        db.SeedPluginInstance(device.Sources.Single().PluginInstanceId);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();

        var reference = new DeviceReference("scene", Guid.NewGuid(), "action:one", device.Id,
            "switch.channels[2].isOn", null, null, DeviceReferenceKind.Write);
        var key = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        var store = new EfDeviceModelFindingStore(db);
        var moved = new DeviceModelFindingProposal(reference, "device.channel.renumbered", FindingSeverity.Error, "Moved to 5.");
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(
            new HashSet<DeviceModelReferenceKey> { key }, [moved], ScanScope.References)), null, Now, HoldSettling.PlaceAndLift, CancellationToken.None);

        var broken = new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Capability missing.");
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(
            new HashSet<DeviceModelReferenceKey> { key }, [broken], ScanScope.References)), null, Now.AddMinutes(1), HoldSettling.PlaceAndLift, CancellationToken.None);

        var finding = await db.DeviceModelFindings.SingleAsync(item => item.ClearedAtUtc == null);
        finding.Code.Should().Be("device.capability.missing");
        finding.Message.Should().Be("Capability missing.");
    }

    [Fact]
    public async Task Renumbered_finding_escalates_when_a_later_structural_scan_is_error_severity()
    {
        var dbName = $"{nameof(Renumbered_finding_escalates_when_a_later_structural_scan_is_error_severity)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var device = MakeDevice(Guid.NewGuid());
        db.SeedPluginInstance(device.Sources.Single().PluginInstanceId);
        db.LogicalDevices.Add(device);
        var firstEventId = Guid.NewGuid();
        var eventDeltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
                "switch.channels", 2, 5),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(firstEventId, device.Id, device.Sources.Single().Id,
            "capabilities-changed", "Breaking", null, null, eventDeltas, Now));
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Automation workflow", null, "{}", null, null, true, creatorId, Now);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Automation", null, workflow.Id, null, true, true, creatorId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var reference = new DeviceReference("automation", automation.Id, "trigger:one", device.Id,
            "switch.channels[2].isOn", 2, null, DeviceReferenceKind.Write);
        var key = new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference);
        var store = new EfDeviceModelFindingStore(db);
        var renumbered = new DeviceModelFindingProposal(reference, "device.channel.renumbered", FindingSeverity.Warning, "Moved to 5.");
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { key }, [renumbered], ScanScope.References)),
            firstEventId, Now, HoldSettling.PlaceAndLift, CancellationToken.None);

        var missing = new DeviceModelFindingProposal(reference, "device.channel.missing", FindingSeverity.Error, "Channel unavailable.");
        await store.ReconcileDeviceAsync(device.Id, (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey> { key }, [missing], ScanScope.References)),
            Guid.NewGuid(), Now.AddMinutes(1), HoldSettling.PlaceAndLift, CancellationToken.None);

        var finding = await db.DeviceModelFindings.SingleAsync(item => item.ClearedAtUtc == null);
        finding.Code.Should().Be("device.channel.renumbered");
        finding.Message.Should().Be("Moved to 5.");
        finding.ModelEventId.Should().Be(firstEventId);
        finding.Severity.Should().Be(FindingSeverity.Error);
        (await db.StoredAutomationAsync(automation.Id)).HeldFor().Should().Equal(AutomationDisabledReasons.DeviceModel);
    }

    [Fact]
    public async Task Deleting_a_device_cascades_its_findings()
    {
        var dbName = $"{nameof(Deleting_a_device_cascades_its_findings)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var device = MakeDevice(pluginId);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        db.DeviceModelFindings.Add(Finding(device.Id));
        await db.SaveChangesAsync();

        db.LogicalDevices.Remove(device);
        await db.SaveChangesAsync();

        (await db.DeviceModelFindings.CountAsync()).Should().Be(0);
    }

    private static async Task<Guid> SeedDeviceAsync(ReeveDbContext db)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var device = MakeDevice(pluginId);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        return device.Id;
    }

    private static LogicalDevice MakeDevice(Guid pluginId)
    {
        var source = new DeviceSource(pluginId, $"source-{Guid.NewGuid():N}", "Light", "test", Now);
        return new LogicalDevice(Guid.NewGuid(), "Light", "Test", null, source, Now);
    }

    private static DeviceModelFinding Finding(Guid deviceId, Guid? objectId = null) => new(Guid.NewGuid(), deviceId, "scene", objectId ?? Guid.NewGuid(),
        "action:one", "device.capability.missing", "Missing", FindingSeverity.Error, null, Now);
}
