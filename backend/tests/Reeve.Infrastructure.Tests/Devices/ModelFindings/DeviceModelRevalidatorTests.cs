using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public abstract class RevalidatorScenario
{
    protected static readonly Guid DeviceId = Guid.NewGuid();
    protected static readonly Guid ObjectId = Guid.NewGuid();
    protected static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T12:00:00Z");
    protected static Automation MakeAutomation(bool isEnabled) => new(Guid.NewGuid(), "Test", null, Guid.NewGuid(), null,
        isEnabled, false, Guid.NewGuid(), Now);

    protected static (DeviceModelRevalidator Revalidator, CapturingStore Store) Build(
        DeviceReference reference, IReadOnlyList<CapabilityAvailabilityDescriptor?>? descriptors = null, IDeviceModelAlerts? alerts = null,
        IReadOnlyList<DeviceSourceModel>? sources = null)
    {
        var store = new CapturingStore(descriptors ?? [], sources);
        var delta = Substitute.For<IDeviceModelFindingDeltaNotifier>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var revalidator = new DeviceModelRevalidator(store, [new FakeReferenceSource(reference.ObjectType, [reference])], clock, delta, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelRevalidator>.Instance, alerts ?? Substitute.For<IDeviceModelAlerts>());
        return (revalidator, store);
    }

    protected sealed class CapturingStore(IReadOnlyList<CapabilityAvailabilityDescriptor?> descriptors, IReadOnlyList<DeviceSourceModel>? sources = null) : IDeviceModelFindingStore
    {
        public List<DeviceModelFinding> Findings { get; } = [];
        public List<Automation> Automations { get; } = [];
        public List<DeviceModelFindingProposal> LastProposals { get; private set; } = [];
        public List<Guid> ScannedDevices { get; } = [];
        public DeviceModelFindingEvaluation? LastEvaluation { get; private set; }
        public List<ModelScanKind> ScanKinds { get; } = [];
        public List<ResumedAutomation> Resumed { get; } = [];

        public DeviceRetirement? Retired { get; set; }

        public string? DeviceName { get; set; }

        public Task<IReadOnlyList<DisabledAutomation>> ReapplyBlockingAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DisabledAutomation>>([]);

        public Task<DeviceModelReconcileResult> ReconcileDeviceAsync(Guid deviceId,
            Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
            Guid? modelEventId, DateTimeOffset now, CancellationToken cancellationToken, ModelScanKind scan = ModelScanKind.Other)
        {
            ScanKinds.Add(scan);
            var evaluation = evaluate(new DeviceModelScanInput(sources ?? ScanSources.From(descriptors), new Dictionary<ChannelRenumberKey, int?>(), Retired, DeviceName: DeviceName), cancellationToken).GetAwaiter().GetResult();
            ScannedDevices.Add(deviceId);
            LastEvaluation = evaluation;
            LastProposals = evaluation.Findings.ToList();
            var keys = LastProposals.Select(item => (item.Reference.ObjectType, item.Reference.ObjectId, item.Reference.Reference)).ToHashSet();
            foreach (var finding in Findings.Where(finding => finding.DeviceId == deviceId && finding.ClearedAtUtc == null))
                if ((evaluation.Scope == ScanScope.Complete || evaluation.EvaluatedReferences.Contains(new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference))
                        || (evaluation.Scope == ScanScope.ReferencesAndOpenFindings && finding.ObjectType == evaluation.ObjectType && finding.ObjectId == evaluation.ObjectId))
                    && !keys.Contains((finding.ObjectType, finding.ObjectId, finding.Reference))) finding.Clear(now);
            foreach (var proposal in LastProposals)
            {
                var old = Findings.FirstOrDefault(finding => finding.DeviceId == deviceId && finding.ObjectType == proposal.Reference.ObjectType
                    && finding.ObjectId == proposal.Reference.ObjectId && finding.Reference == proposal.Reference.Reference && finding.ClearedAtUtc == null);
                if (old is { Severity: FindingSeverity.Error } && proposal.Severity == FindingSeverity.Warning && old.Code != proposal.Code) continue;
                if (old is not null && old.Code == proposal.Code)
                {
                    old.Reraise(evaluation.KeepExistingSeverity || old.Severity == FindingSeverity.Error ? old.Severity : proposal.Severity, proposal.Message, modelEventId);
                    continue;
                }
                if (old is not null) old.Clear(now);
                Findings.Add(new DeviceModelFinding(Guid.NewGuid(), deviceId, proposal.Reference.ObjectType, proposal.Reference.ObjectId,
                    proposal.Reference.Reference, proposal.Code, proposal.Message, proposal.Severity, modelEventId, now));
            }
            var errorAutomationIds = Findings.Where(item => item.DeviceId == deviceId && item.ClearedAtUtc == null
                    && item.Severity == FindingSeverity.Error && item.ObjectType == "automation")
                .Select(item => item.ObjectId).ToHashSet();
            var disabled = Automations.Where(item => errorAutomationIds.Contains(item.Id) && item.DisableForDeviceModel(now))
                .Select(item => new DisabledAutomation(item.Id, item.Name,
                    Findings.Where(finding => finding.ObjectId == item.Id && finding.ClearedAtUtc == null && finding.Severity == FindingSeverity.Error)
                        .Select(finding => finding.Message).FirstOrDefault())).ToArray();
            return Task.FromResult(new DeviceModelReconcileResult(Findings
                .Select(item => (item.ObjectType, item.ObjectId)).Distinct().ToArray(), disabled, Resumed.ToArray()));
        }

        public Task<IReadOnlyList<Guid>> ReadDeviceIdsForObjectAsync(string objectType, Guid objectId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>(Findings.Where(item => item.ObjectType == objectType && item.ObjectId == objectId && item.ClearedAtUtc is null)
                .Select(item => item.DeviceId).Distinct().ToArray());

        public bool DeviceRemoved { get; set; }

        public string? ReplacementName { get; set; }

        public Task<DeviceAlertSummary?> ReadDeviceAlertSummaryAsync(Guid deviceId, CancellationToken cancellationToken)
        {
            if (DeviceRemoved) return Task.FromResult<DeviceAlertSummary?>(null);
            var open = Findings.Where(item => item.DeviceId == deviceId && item.ClearedAtUtc is null && item.Severity == FindingSeverity.Error).ToArray();
            return Task.FromResult<DeviceAlertSummary?>(new DeviceAlertSummary("Test device", Retired is not null, ReplacementName,
                open.Select(item => (item.ObjectType, item.ObjectId)).Distinct().Count(),
                open.Select(item => new DeviceAlertFinding(item.ObjectType, item.ObjectId, item.Code)).ToArray()));
        }

        public Task<IReadOnlyList<Guid>> ReadAlertReconciliationDeviceIdsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>(Findings.Where(item => item.ClearedAtUtc is null && item.Severity == FindingSeverity.Error)
                .Select(item => item.DeviceId).Distinct().ToArray());

        public Task<IReadOnlyList<Guid>> ReadStaleDisabledAutomationAlertIdsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    protected sealed class FakeReferenceSource(string objectType, IReadOnlyList<DeviceReference> references) : IDeviceReferenceSource
    {
        public string ObjectType => objectType;
        public Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>(references.Where(reference => reference.DeviceId == deviceId).ToArray());
        public Task<IReadOnlyList<DeviceReference>> ReadForObjectAsync(Guid objectId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>(references.Where(reference => reference.ObjectId == objectId).ToArray());
        public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }
}

public sealed class AutomationTriggerModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Revalidating_a_device_syncs_its_alert_after_the_notification()
    {
        var reference = new DeviceReference("automation", ObjectId, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead);
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var (revalidator, _) = Build(reference, alerts: alerts);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        await alerts.Received(1).SyncDevicesAsync(Arg.Is<IEnumerable<Guid>>(ids => ids.Single() == DeviceId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Saving_an_object_syncs_the_alert_of_every_device_it_touches()
    {
        var reference = new DeviceReference("automation", ObjectId, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead);
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var (revalidator, _) = Build(reference, alerts: alerts);
        var before = Guid.NewGuid();

        await revalidator.RevalidateObjectAsync("automation", ObjectId, [before], CancellationToken.None);

        var synced = alerts.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IDeviceModelAlerts.SyncDevicesAsync))
            .SelectMany(call => (IEnumerable<Guid>)call.GetArguments()[0]!).ToArray();
        synced.Should().BeEquivalentTo([DeviceId, before]);
    }

    [Fact]
    public async Task An_automation_the_reconcile_disabled_is_reported_with_the_device_model_reason()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var (revalidator, store) = Build(reference, alerts: alerts);
        store.Retired = new DeviceRetirement(true);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        await alerts.Received(1).AutomationsDisabledAsync(
            Arg.Is<IEnumerable<DisabledAutomation>>(items => items.Single().Id == automation.Id),
            AutomationDisabledReasons.DeviceModel, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_scan_that_disables_an_automation_raises_an_alert_naming_the_device_and_the_channel_it_lost()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:channel", DeviceId, "switch.channels[3].isOn", 3, null, DeviceReferenceKind.StateRead);
        var registry = Substitute.For<IAlertRegistry>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var alerts = new DeviceModelAlerts(Substitute.For<IDeviceModelFindingStore>(), registry, Substitute.For<IAuditWriter>(), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelAlerts>.Instance);
        var (revalidator, store) = Build(reference, [new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, "one", "One", Controllable: true)],
            }])], alerts);
        store.DeviceName = "Hallway";
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        await registry.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == "automation.disabled"
            && request.Payload.Message == "Automation 'Test' was disabled: Channel 3 of device 'Hallway' is no longer declared."), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ModelScanKind.JobTableRow)]
    [InlineData(ModelScanKind.Other)]
    public async Task A_device_scan_runs_as_the_kind_its_caller_names_and_an_object_scan_is_never_a_job_table_scan(ModelScanKind named)
    {
        var reference = new DeviceReference("automation", ObjectId, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Passthrough, null, null, named, CancellationToken.None);
        await revalidator.RevalidateObjectAsync("automation", ObjectId, [], CancellationToken.None);

        store.ScanKinds.Should().Equal(named, ModelScanKind.Other);
    }

    [Fact]
    public async Task An_automation_the_reconcile_resumed_is_reported_to_the_alerts()
    {
        var reference = new DeviceReference("automation", ObjectId, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var (revalidator, store) = Build(reference, alerts: alerts);
        store.Resumed.Add(new ResumedAutomation(ObjectId, "Porch", Now));

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Passthrough, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        await alerts.Received(1).AutomationsResumedAsync(Arg.Is<IEnumerable<ResumedAutomation>>(items => items.Single().Id == ObjectId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_alert_store_leaves_the_notification_done()
    {
        var reference = new DeviceReference("automation", ObjectId, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead);
        var registry = Substitute.For<IAlertRegistry>();
        registry.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("alert store down")));
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException<bool>(new InvalidOperationException("alert store down")));
        var store = new CapturingStore([]);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var delta = Substitute.For<IDeviceModelFindingDeltaNotifier>();
        var alerts = new DeviceModelAlerts(store, registry, Substitute.For<IAuditWriter>(), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelAlerts>.Instance);
        var revalidator = new DeviceModelRevalidator(store, [new FakeReferenceSource("automation", [reference])], clock, delta,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelRevalidator>.Instance, alerts);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        await delta.Received(1).NotifyDeviceModelFindingsChangedAsync(Arg.Any<DeviceModelFindingsChangedEvent>(), Arg.Any<CancellationToken>());
        store.Findings.Should().ContainSingle();
    }

    [Fact]
    public async Task Retired_device_blocks_references_without_naming_the_replacement()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(true);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        store.LastProposals.Single().Severity.Should().Be(FindingSeverity.Error);
        store.LastProposals.Single().Message.Should().Contain("replaced").And.NotContain("removed");
        automation.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Retired_device_with_a_removed_replacement_says_so()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(false);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Message.Should().Contain("removed");
    }

    [Fact]
    public async Task Saving_an_object_that_points_at_a_retired_device_raises_the_replaced_finding()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(true);
        store.Automations.Add(automation);

        await revalidator.RevalidateObjectAsync("automation", automation.Id, [], CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        automation.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_retired_device_a_whole_device_reference_names_raises_the_replaced_finding_and_a_live_one_nothing()
    {
        var reference = new DeviceReference("babymonitor", ObjectId, "camera", DeviceId, null, null, null, DeviceReferenceKind.Device);
        var (revalidator, store) = Build(reference);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        store.LastProposals.Should().BeEmpty();

        store.Retired = new DeviceRetirement(true);
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        store.LastProposals.Single().Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public async Task Retired_device_does_not_raise_findings_for_channel_labels()
    {
        var reference = new DeviceReference("device", ObjectId, "label:one", DeviceId, "light.channels", 1, null, DeviceReferenceKind.ChannelLabel);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(true);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.LastProposals.Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_trigger_target_becomes_an_error()
    {
        var (revalidator, store) = Build(new("automation", ObjectId, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        store.LastProposals.Single().Code.Should().Be("device.capability.missing");
        store.LastProposals.Single().Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public async Task A_device_scan_raises_an_error_for_a_target_missing_beside_a_source_that_carries_no_descriptor()
    {
        var reference = new DeviceReference("scene", ObjectId, "action:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var typed = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]);
        var (revalidator, store) = Build(reference, sources:
        [
            new DeviceSourceModel(typed, "Light", HostOwned: false),
            new DeviceSourceModel(null, "Unknown", HostOwned: false),
            new DeviceSourceModel(null, "Light", HostOwned: true),
        ]);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.Findings.Single().Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public async Task A_device_scan_raises_a_warning_while_a_typed_plugin_source_awaits_its_descriptor()
    {
        var reference = new DeviceReference("scene", ObjectId, "action:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var typed = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]);
        var (revalidator, store) = Build(reference, sources:
        [
            new DeviceSourceModel(typed, "Light", HostOwned: false),
            new DeviceSourceModel(null, "Light", HostOwned: false),
        ]);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.Findings.Single().Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public async Task Revalidation_keeps_an_operator_disabled_automation_disabled_after_the_finding_is_cleared()
    {
        var automation = MakeAutomation(isEnabled: false);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        automation.IsEnabled.Should().BeFalse();
        automation.EnabledBeforeModelDisable.Should().BeFalse();
        await revalidator.RevalidateObjectAsync("automation", automation.Id, [], CancellationToken.None);
        automation.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public Task Operator_disabled_automation_stays_disabled_and_clearing_does_not_reenable_it()
    {
        var automation = MakeAutomation(isEnabled: false);
        automation.DisableForDeviceModel(Now);
        automation.IsEnabled.Should().BeFalse();
        automation.EnabledBeforeModelDisable.Should().BeFalse();
        automation.ClearModelDisable();
        automation.IsEnabled.Should().BeFalse();
        return Task.CompletedTask;
    }
}

public sealed class SceneActionModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Missing_scene_write_target_becomes_an_error_finding()
    {
        var (revalidator, store) = Build(new("scene", ObjectId, "action:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        store.LastProposals.Single().Code.Should().Be("device.capability.missing");
        store.LastProposals.Single().Reference.Kind.Should().Be(DeviceReferenceKind.Write);
    }
}

public sealed class WorkflowNodeModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Missing_workflow_node_target_becomes_an_error_finding()
    {
        var (revalidator, store) = Build(new("workflow", ObjectId, "node:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        store.LastProposals.Single().Code.Should().Be("device.capability.missing");
    }
}

public sealed class ChannelLabelModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Undeclared_channel_label_becomes_a_warning()
    {
        var (revalidator, store) = Build(new("device", DeviceId, "label:light.channels:2", DeviceId, "light.channels", 2, null, DeviceReferenceKind.ChannelLabel));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        store.LastProposals.Single().Code.Should().Be("device.channel.labels-orphaned");
        store.LastProposals.Single().Severity.Should().Be(FindingSeverity.Warning);
    }
}

public sealed class ModelFindingReplaceSetTests : RevalidatorScenario
{
    [Fact]
    public async Task Passthrough_warning_does_not_replace_an_existing_error()
    {
        var reference = new DeviceReference("scene", ObjectId, "action:one", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var (revalidator, store) = Build(reference);
        var existing = new DeviceModelFinding(Guid.NewGuid(), DeviceId, "scene", ObjectId, reference.Reference,
            "device.capability.kind-changed", "Prior error", FindingSeverity.Error, null, Now);
        store.Findings.Add(existing);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Passthrough, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        existing.Severity.Should().Be(FindingSeverity.Error);
        existing.Code.Should().Be("device.capability.kind-changed");
        existing.ClearedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Revalidation_clears_stale_pairs_and_clear_object_clears_remaining_findings()
    {
        var reference = new DeviceReference("scene", ObjectId, "action:old", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var (revalidator, store) = Build(reference, [new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness")])]);
        store.Findings.Add(new DeviceModelFinding(Guid.NewGuid(), DeviceId, "scene", ObjectId, "stale", "device.capability.missing",
            "missing", FindingSeverity.Error, null, Now));

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.Findings.Should().ContainSingle(finding => finding.Reference == "stale" && finding.ClearedAtUtc.HasValue);
        store.Findings.Should().NotContain(finding => finding.Reference == "action:old" && finding.ClearedAtUtc == null);
        var open = new DeviceModelFinding(Guid.NewGuid(), DeviceId, "scene", ObjectId, "action:current", "device.capability.missing",
            "missing", FindingSeverity.Error, null, Now);
        store.Findings.Add(open);
        await revalidator.RevalidateObjectAsync("scene", ObjectId, [], CancellationToken.None);
        open.ClearedAtUtc.Should().Be(Now);
    
    }

}

public sealed class ObjectSaveScanTests : RevalidatorScenario
{
    [Fact]
    public async Task A_save_scans_the_devices_before_the_write_after_it_and_those_with_open_findings()
    {
        var after = Guid.NewGuid();
        var before = Guid.NewGuid();
        var withFinding = Guid.NewGuid();
        var (revalidator, store) = Build(new("automation", ObjectId, "trigger:key", after, "light.isOn", null, null, DeviceReferenceKind.StateRead));
        store.Findings.Add(new DeviceModelFinding(Guid.NewGuid(), withFinding, "automation", ObjectId, "trigger:stale",
            "device.capability.missing", "Missing", FindingSeverity.Error, null, Now));

        await revalidator.RevalidateObjectAsync("automation", ObjectId, [before], CancellationToken.None);

        store.ScannedDevices.Should().BeEquivalentTo([after, before, withFinding]);
    }

    [Fact]
    public async Task A_save_with_no_references_still_scans_the_devices_it_leaves_and_closes_the_findings_there()
    {
        var left = Guid.NewGuid();
        var (revalidator, store) = Build(new("scene", Guid.NewGuid(), "action:other", Guid.NewGuid(), "light.isOn", null, null, DeviceReferenceKind.Write));
        var stale = new DeviceModelFinding(Guid.NewGuid(), left, "scene", ObjectId, "action:gone", "device.capability.missing", "Missing",
            FindingSeverity.Error, null, Now);
        store.Findings.Add(stale);

        await revalidator.RevalidateObjectAsync("scene", ObjectId, [left], CancellationToken.None);

        stale.ClearedAtUtc.Should().Be(Now);
        store.ScannedDevices.Should().Contain(left);
    }

    [Fact]
    public async Task A_save_evaluates_its_own_object_and_keeps_the_severity_of_existing_findings()
    {
        var (revalidator, store) = Build(new("automation", ObjectId, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead));

        await revalidator.RevalidateObjectAsync("automation", ObjectId, [], CancellationToken.None);

        store.LastEvaluation.Should().NotBeNull();
        store.LastEvaluation!.Scope.Should().Be(ScanScope.ReferencesAndOpenFindings);
        store.LastEvaluation.ObjectId.Should().Be(ObjectId);
        store.LastEvaluation.KeepExistingSeverity.Should().BeTrue();
    }

    [Fact]
    public async Task A_device_scan_may_raise_a_warning_but_a_save_may_not()
    {
        var undescribed = new CapabilityAvailabilityDescriptor?[] { null };
        var reference = new DeviceReference("scene", ObjectId, "action:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var (revalidator, store) = Build(reference, undescribed);
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        var finding = store.Findings.Single();
        finding.Severity.Should().Be(FindingSeverity.Warning);
        var described = new CapturingStore([new CapabilityAvailabilityDescriptor(DeviceType.Light, [])]);
        described.Findings.Add(finding);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var onDescribed = new DeviceModelRevalidator(described, [new FakeReferenceSource("scene", [reference])], clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.ModelFindings.DeviceModelRevalidator>.Instance, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());

        await onDescribed.RevalidateObjectAsync("scene", ObjectId, [], CancellationToken.None);
        finding.Severity.Should().Be(FindingSeverity.Warning);

        await onDescribed.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        finding.Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public async Task The_devices_an_object_references_are_read_from_its_own_sources_only()
    {
        var device = Guid.NewGuid();
        var (revalidator, _) = Build(new("scene", ObjectId, "action:key", device, "light.isOn", null, null, DeviceReferenceKind.Write));

        (await revalidator.ReadReferencedDeviceIdsAsync("scene", ObjectId, CancellationToken.None)).Should().Equal(device);
        (await revalidator.ReadReferencedDeviceIdsAsync("automation", ObjectId, CancellationToken.None)).Should().BeEmpty();
    }
}

public sealed class ChangedCapabilityModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Only_references_for_changed_keys_are_evaluated_and_other_findings_survive()
    {
        var changed = new DeviceReference("scene", ObjectId, "action:changed", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var untouched = new DeviceReference("scene", ObjectId, "action:untouched", DeviceId, "switch.isOn", null, null, DeviceReferenceKind.Write);
        var store = new CapturingStore([]);
        var delta = Substitute.For<IDeviceModelFindingDeltaNotifier>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var source = new FakeReferenceSource("scene", [changed, untouched]);
        var revalidator = new DeviceModelRevalidator(store, [source], clock, delta, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelRevalidator>.Instance, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
        var existing = new DeviceModelFinding(Guid.NewGuid(), DeviceId, "scene", ObjectId, untouched.Reference,
            "device.capability.missing", "Existing", FindingSeverity.Error, null, Now);
        store.Findings.Add(existing);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Passthrough, null,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "light.brightness" }, ModelScanKind.JobTableRow, CancellationToken.None);

        store.LastProposals.Should().ContainSingle(proposal => proposal.Reference.Reference == changed.Reference);
        existing.ClearedAtUtc.Should().BeNull();
    }
}

public sealed class DeviceModelFindingsAcceptanceTests : RevalidatorScenario
{
    [Fact]
    public async Task Dropping_a_channel_finds_each_reference_and_disables_the_automation_before_a_run()
    {
        var automation = MakeAutomation(isEnabled: true);
        var sceneId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var refs = new IDeviceReferenceSource[]
        {
            new FakeReferenceSource("automation", [new("automation", automation.Id, "trigger:channel", deviceId, "switch.channels[1].isOn", 1, null, DeviceReferenceKind.StateRead)]),
            new FakeReferenceSource("scene", [new("scene", sceneId, "action:channel", deviceId, "switch.channels[1].isOn", 1, null, DeviceReferenceKind.Write)]),
            new FakeReferenceSource("workflow", [new("workflow", workflowId, "block:channel", deviceId, "switch.channels[1].isOn", 1, null, DeviceReferenceKind.Write)]),
        };
        var store = new CapturingStore([new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, "one", "One", Controllable: true)],
            }])]);
        store.Automations.Add(automation);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var revalidator = new DeviceModelRevalidator(store, refs, clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.ModelFindings.DeviceModelRevalidator>.Instance, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());

        await revalidator.RevalidateDeviceAsync(deviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        store.Findings.Where(item => item.ClearedAtUtc is null).Select(item => (item.ObjectType, item.Code))
            .Should().BeEquivalentTo(new[]
            {
                ("automation", "device.channel.missing"),
                ("scene", "device.channel.missing"),
                ("workflow", "device.channel.missing"),
            });
        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().Be(Now);
    }
}
