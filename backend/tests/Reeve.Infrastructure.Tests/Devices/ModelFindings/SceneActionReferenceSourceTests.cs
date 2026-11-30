using AwesomeAssertions;
using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class SceneActionReferenceSourceTests
{
    private static readonly Guid DeviceId = Guid.NewGuid();

    private static SceneDeviceAction Action(string key) =>
        new(Guid.NewGuid(), Guid.NewGuid(), DeviceId, key, "{}", DateTimeOffset.UtcNow);

    [Fact]
    public void A_vendor_key_action_yields_no_reference_while_a_canonical_one_does()
    {
        var vendor = Action("state_l1");
        var canonical = Action("light.brightness");
        var types = new Dictionary<Guid, string> { [DeviceId] = "Light" };

        var references = SceneActionReferenceSource.Canonical([vendor, canonical], types);

        references.Where(r => r.CapabilityKey is not null).Should().ContainSingle().Which.CapabilityKey.Should().Be("light.brightness");
    }

    [Fact]
    public void A_channel_member_key_of_the_devices_type_is_canonical_and_another_types_is_not()
    {
        var own = Action("switch.channels[2].isOn");
        var foreign = Action("outlet.channels[2].isOn");
        var types = new Dictionary<Guid, string> { [DeviceId] = "Switch" };

        var references = SceneActionReferenceSource.Canonical([own, foreign], types);

        references.Where(r => r.CapabilityKey is not null).Should().ContainSingle().Which.CapabilityKey.Should().Be("switch.channels[2].isOn");
    }

    [Fact]
    public void An_action_on_a_device_of_unknown_type_yields_no_reference()
    {
        var types = new Dictionary<Guid, string> { [DeviceId] = "Unknown" };

        SceneActionReferenceSource.Canonical([Action("light.isOn")], types).Should().NotBeEmpty().And.OnlyContain(r => r.CapabilityKey == null);
    }

    [Fact]
    public void A_vendor_key_action_on_a_retired_device_keeps_device_replaced_and_blocks_purge()
    {
        var types = new Dictionary<Guid, string> { [DeviceId] = "Light" };
        var references = SceneActionReferenceSource.Canonical([Action("state_l1")], types);
        var input = new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), new DeviceRetirement(true));

        var evaluation = DeviceModelRevalidator.EvaluateReferences(input, references, RevalidationMode.Structural, ScanScope.Complete);

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        var hasReferences = references.Any(RetiredDeviceReferences.Keeps);
        RetiredDevicePurgeEligibility.CanPurge(true, DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow, hasReferences, false)
            .Should().BeFalse();
    }

    [Fact]
    public void A_vendor_key_action_on_an_active_device_raises_no_finding()
    {
        var types = new Dictionary<Guid, string> { [DeviceId] = "Light" };
        var references = SceneActionReferenceSource.Canonical([Action("state_l1")], types);
        var input = new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), null);

        DeviceModelRevalidator.EvaluateReferences(input, references, RevalidationMode.Structural, ScanScope.Complete)
            .Findings.Should().BeEmpty();
    }

    private static SceneDeviceAction ValueAction(string key, DeviceCommandValue value) =>
        ValueAction(key, JsonSerializer.Serialize(value, CapabilityDescriptorSerialization.Options));

    private static SceneDeviceAction ValueAction(string key, string targetValueJson) =>
        new(Guid.NewGuid(), Guid.NewGuid(), DeviceId, key, targetValueJson, DateTimeOffset.UtcNow);

    private static IReadOnlyList<DeviceModelFindingProposal> Scan(IReadOnlyList<DeviceReference> references, double max) =>
        StoredValueScan.Of(references, DeviceType.Light, StoredValueScan.Brightness(max));

    [Fact]
    public void A_range_narrowed_below_the_stored_value_raises_the_finding_on_the_scene()
    {
        var action = ValueAction("light.brightness", DeviceCommandValue.Number("light.brightness", 80));
        var references = SceneActionReferenceSource.Canonical([action], new Dictionary<Guid, string> { [DeviceId] = "Light" });

        var finding = Scan(references, 50).Should().ContainSingle().Which;

        finding.Code.Should().Be("device.capability.value-domain-changed");
        finding.Reference.ObjectType.Should().Be("scene");
        finding.Reference.ObjectId.Should().Be(action.SceneId);
    }

    [Fact]
    public void A_stored_value_still_inside_the_range_raises_nothing()
    {
        var action = ValueAction("light.brightness", DeviceCommandValue.Number("light.brightness", 80));
        var references = SceneActionReferenceSource.Canonical([action], new Dictionary<Guid, string> { [DeviceId] = "Light" });

        Scan(references, 100).Should().BeEmpty();
    }

    [Fact]
    public void A_stored_value_that_does_not_read_back_is_left_unjudged()
    {
        var action = ValueAction("light.brightness", "{");
        var references = SceneActionReferenceSource.Canonical([action], new Dictionary<Guid, string> { [DeviceId] = "Light" });

        references.Should().ContainSingle().Which.StoredValue.Should().BeNull();
        Scan(references, 50).Should().BeEmpty();
    }

    [Fact]
    public void A_stored_value_with_a_lone_surrogate_is_left_unjudged_and_the_sibling_action_keeps_its_value()
    {
        var bad = ValueAction("light.brightness", """{"key":"light.brightness","kind":"Text","textValue":"abc\uD800 a stored text that cannot be read"}""");
        var good = ValueAction("light.brightness", DeviceCommandValue.Number("light.brightness", 80));

        var references = SceneActionReferenceSource.Canonical([bad, good], new Dictionary<Guid, string> { [DeviceId] = "Light" });

        references.Should().HaveCount(2);
        references.Single(r => r.Reference == $"action:{bad.Id}:light.brightness").StoredValue.Should().BeNull();
        references.Single(r => r.Reference == $"action:{good.Id}:light.brightness").StoredValue.Should().NotBeNull();
    }
}
