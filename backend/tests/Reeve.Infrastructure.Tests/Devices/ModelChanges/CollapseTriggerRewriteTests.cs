using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseTriggerRewriteTests
{
    private static readonly Guid Old = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid New = Guid.Parse("00000000-0000-0000-0000-0000000000a0");

    private static CollapsePlan Plan(string newChannelKey, params (int? OldChannel, int NewChannel)[] mappings) =>
        new(New, newChannelKey,
            [new CollapseDevicePlan(Old, [], true, mappings.Select(m => new CollapseChannelMapping(m.OldChannel, m.NewChannel)).ToList())], []);

    [Fact]
    public void A_state_trigger_moves_to_the_new_device_and_channel_key()
    {
        var rewritten = CollapseTriggerRewrite.Rewrite(
            $$"""{"deviceId":"{{Old}}","canonicalCapabilityKey":"light.isOn","toValue":"true"}""", false, Old, Plan("outlet.channels", (null, 2)));

        var node = JsonNode.Parse(rewritten!)!;
        node["deviceId"]!.GetValue<string>().Should().Be(New.ToString());
        node["canonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[2].isOn");
        node["toValue"]!.GetValue<string>().Should().Be("true", "unrelated settings survive");
    }

    [Fact]
    public void A_trigger_whose_key_has_no_counterpart_is_left_on_the_old_device()
    {
        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}","canonicalCapabilityKey":"outlet.power.power"}""", false, Old,
            Plan("outlet.channels", (null, 2))).Should().BeNull();
    }

    [Theory]
    [InlineData("""0""", "1")]
    [InlineData("""
        "0"
        """, "\"1\"")]
    public void A_device_event_button_follows_its_channel_in_the_kind_it_was_written(string written, string expected)
    {
        var rewritten = CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}","buttonIndex":{{written}}}""", true, Old,
            Plan("scenecontroller.channels", (0, 1)));

        JsonNode.Parse(rewritten!)!["buttonIndex"]!.ToJsonString().Should().Be(expected);
    }

    [Fact]
    public void A_button_the_collapse_does_not_carry_leaves_the_whole_trigger_alone()
    {
        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}","buttonIndex":3}""", true, Old,
            Plan("scenecontroller.channels", (0, 1))).Should().BeNull();
    }

    [Fact]
    public void A_trigger_on_another_device_or_without_a_reference_is_not_touched()
    {
        var other = Guid.NewGuid();
        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{other}}","canonicalCapabilityKey":"light.isOn"}""", false, Old,
            Plan("outlet.channels", (null, 2))).Should().BeNull();
        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}"}""", false, Old, Plan("outlet.channels", (null, 2))).Should().BeNull();
        CollapseTriggerRewrite.Rewrite("not json", false, Old, Plan("outlet.channels", (null, 2))).Should().BeNull();
    }

    [Fact]
    public void A_device_event_without_a_button_follows_the_one_channel_its_whole_device_became()
    {
        var rewritten = CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}","eventType":"pressed"}""", true, Old,
            Plan("scenecontroller.channels", (null, 3)));

        var node = JsonNode.Parse(rewritten!)!;
        node["deviceId"]!.GetValue<string>().Should().Be(New.ToString());
        node["buttonIndex"]!.GetValue<int>().Should().Be(3);
        node["eventType"]!.GetValue<string>().Should().Be("pressed");
    }

    [Fact]
    public void A_device_event_without_a_button_stays_put_when_the_device_has_no_single_channel_to_take_it()
    {
        var channelsOnly = Plan("scenecontroller.channels", (0, 1), (1, 2));
        var notAController = Plan("outlet.channels", (null, 2));

        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}"}""", true, Old, channelsOnly).Should().BeNull();
        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}"}""", true, Old, notAController).Should().BeNull();
    }

    [Fact]
    public void A_device_bound_trigger_that_is_not_a_device_event_never_takes_a_button()
    {
        CollapseTriggerRewrite.Rewrite($$"""{"deviceId":"{{Old}}"}""", false, Old, Plan("scenecontroller.channels", (null, 3))).Should().BeNull();
    }

    [Fact]
    public void A_trigger_the_rewrite_leaves_on_the_old_device_is_still_a_reference_the_scan_can_report()
    {
        var trigger = new AutomationTrigger(Guid.NewGuid(), Guid.NewGuid(), "DeviceEvent", $$"""{"deviceId":"{{Old}}"}""", true, DateTimeOffset.UnixEpoch);

        var references = AutomationTriggerReferenceSource.Read([trigger], Old);

        references.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
        RetiredDeviceReferences.Keeps(references[0]).Should().BeTrue("a retired device with such a trigger raises device.replaced");
    }

    [Fact]
    public void Critical_keys_follow_their_channel_and_unmappable_ones_are_dropped()
    {
        var plan = Plan("outlet.channels", (null, 2));

        CollapseRekey.CarriedCriticalKeys("""["light.isOn","outlet.power.power"]""", plan, Old).Should().Equal("outlet.channels[2].isOn");
        CollapseRekey.CarriedCriticalKeys("not json", plan, Old).Should().BeEmpty();
    }
}
