using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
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
        DeviceReference reference, IReadOnlyList<CapabilityAvailabilityDescriptor?>? descriptors = null,
        IReadOnlyList<DeviceSourceModel>? sources = null)
    {
        var store = new CapturingStore(descriptors ?? [], sources);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var revalidator = new DeviceModelRevalidator(store, [new FakeReferenceSource(reference.ObjectType, [reference])], clock);
        return (revalidator, store);
    }

    protected sealed class CapturingStore(IReadOnlyList<CapabilityAvailabilityDescriptor?> descriptors, IReadOnlyList<DeviceSourceModel>? sources = null) : IDeviceModelFindingStore
    {
        public List<DeviceModelFinding> Findings { get; } = [];
        public List<Automation> Automations { get; } = [];
        public List<DeviceModelFindingProposal> LastProposals { get; private set; } = [];

        public DeviceRetirement? Retired { get; set; }

        public string? DeviceName { get; set; }

        public async Task<IReadOnlyList<HoldChange>> SettleObjectsAsync(IReadOnlyCollection<FindingObject> objects,
            Func<CancellationToken, Task<IReadOnlyList<DeviceReference>>> read, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await read(cancellationToken);
            return [];
        }

        public Task<IReadOnlyList<HoldChange>> ReapplyBlockingAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HoldChange>>([]);

        public Task<DeviceModelReconcileResult> ReconcileDeviceAsync(Guid deviceId,
            Func<DeviceModelScanInput, CancellationToken, Task<DeviceModelFindingEvaluation>> evaluate,
            Guid? modelEventId, DateTimeOffset now, HoldSettling settling, CancellationToken cancellationToken)
        {
            var evaluation = evaluate(new DeviceModelScanInput(sources ?? ScanSources.From(descriptors), new Dictionary<ChannelRenumberKey, int?>(), Retired, DeviceName: DeviceName), cancellationToken).GetAwaiter().GetResult();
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
            var stopped = Automations.Where(item => errorAutomationIds.Contains(item.Id))
                .Select(item => (HoldChange)new HoldChange.Stopped(item.Id, item.Name, now, [new AutomationHoldFact(AutomationDisabledReasons.DeviceModel,
                    Findings.Where(finding => finding.ObjectId == item.Id && finding.ClearedAtUtc == null && finding.Severity == FindingSeverity.Error)
                        .Select(finding => finding.Message).FirstOrDefault())])).ToArray();
            return Task.FromResult(new DeviceModelReconcileResult(stopped));
        }
    }

    protected sealed class FakeReferenceSource(string objectType, IReadOnlyList<DeviceReference> references) : IDeviceReferenceSource
    {
        public string ObjectType => objectType;
        public Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>(references.Where(reference => reference.DeviceId == deviceId).ToArray());
        public Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>(references.Where(reference => objectIds.Contains(reference.ObjectId)).ToArray());
        public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }
}

public sealed class AutomationTriggerModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Retired_device_blocks_references_without_naming_the_replacement()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(true);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        store.LastProposals.Single().Severity.Should().Be(FindingSeverity.Error);
        store.LastProposals.Single().Message.Should().Contain("replaced").And.NotContain("removed");
    }

    [Fact]
    public async Task Retired_device_with_a_removed_replacement_says_so()
    {
        var automation = MakeAutomation(isEnabled: true);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.isOn", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(false);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Message.Should().Contain("removed");
    }

    [Fact]
    public async Task A_retired_device_a_whole_device_reference_names_raises_the_replaced_finding_and_a_live_one_nothing()
    {
        var reference = new DeviceReference("babymonitor", ObjectId, "camera", DeviceId, null, null, null, DeviceReferenceKind.Device);
        var (revalidator, store) = Build(reference);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
        store.LastProposals.Should().BeEmpty();

        store.Retired = new DeviceRetirement(true);
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.LastProposals.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        store.LastProposals.Single().Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public async Task Retired_device_does_not_raise_findings_for_channel_labels()
    {
        var reference = new DeviceReference("device", ObjectId, "label:one", DeviceId, "light.channels", 1, null, DeviceReferenceKind.ChannelLabel);
        var (revalidator, store) = Build(reference);
        store.Retired = new DeviceRetirement(true);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.LastProposals.Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_trigger_target_becomes_an_error()
    {
        var (revalidator, store) = Build(new("automation", ObjectId, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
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

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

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

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.Findings.Single().Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public async Task A_device_scan_keeps_an_operator_disabled_automation_disabled()
    {
        var automation = MakeAutomation(isEnabled: false);
        var reference = new DeviceReference("automation", automation.Id, "trigger:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.StateRead);
        var (revalidator, store) = Build(reference);
        store.Automations.Add(automation);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
        automation.IsEnabled.Should().BeFalse();
    }
}

public sealed class SceneActionModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Missing_scene_write_target_becomes_an_error_finding()
    {
        var (revalidator, store) = Build(new("scene", ObjectId, "action:key", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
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
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
        store.LastProposals.Single().Code.Should().Be("device.capability.missing");
    }
}

public sealed class ChannelLabelModelFindingsTests : RevalidatorScenario
{
    [Fact]
    public async Task Undeclared_channel_label_becomes_a_warning()
    {
        var (revalidator, store) = Build(new("device", DeviceId, "label:light.channels:2", DeviceId, "light.channels", 2, null, DeviceReferenceKind.ChannelLabel));
        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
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

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Passthrough, null, null, CancellationToken.None);

        existing.Severity.Should().Be(FindingSeverity.Error);
        existing.Code.Should().Be("device.capability.kind-changed");
        existing.ClearedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Revalidation_clears_stale_pairs()
    {
        var reference = new DeviceReference("scene", ObjectId, "action:old", DeviceId, "light.brightness", null, null, DeviceReferenceKind.Write);
        var (revalidator, store) = Build(reference, [new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness")])]);
        store.Findings.Add(new DeviceModelFinding(Guid.NewGuid(), DeviceId, "scene", ObjectId, "stale", "device.capability.missing",
            "missing", FindingSeverity.Error, null, Now));

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.Findings.Should().ContainSingle(finding => finding.Reference == "stale" && finding.ClearedAtUtc.HasValue);
        store.Findings.Should().NotContain(finding => finding.Reference == "action:old" && finding.ClearedAtUtc == null);
    }
}

public sealed class ObjectSaveScanTests : RevalidatorScenario
{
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
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var source = new FakeReferenceSource("scene", [changed, untouched]);
        var revalidator = new DeviceModelRevalidator(store, [source], clock);
        var existing = new DeviceModelFinding(Guid.NewGuid(), DeviceId, "scene", ObjectId, untouched.Reference,
            "device.capability.missing", "Existing", FindingSeverity.Error, null, Now);
        store.Findings.Add(existing);

        await revalidator.RevalidateDeviceAsync(DeviceId, RevalidationMode.Passthrough, null,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "light.brightness" }, CancellationToken.None);

        store.LastProposals.Should().ContainSingle(proposal => proposal.Reference.Reference == changed.Reference);
        existing.ClearedAtUtc.Should().BeNull();
    }
}

public sealed class DeviceModelFindingsAcceptanceTests : RevalidatorScenario
{
    [Fact]
    public async Task Dropping_a_channel_finds_each_reference()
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
        var revalidator = new DeviceModelRevalidator(store, refs, clock);

        await revalidator.RevalidateDeviceAsync(deviceId, RevalidationMode.Structural, null, null, CancellationToken.None);

        store.Findings.Where(item => item.ClearedAtUtc is null).Select(item => (item.ObjectType, item.Code))
            .Should().BeEquivalentTo(new[]
            {
                ("automation", "device.channel.missing"),
                ("scene", "device.channel.missing"),
                ("workflow", "device.channel.missing"),
            });
    }
}
