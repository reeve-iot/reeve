using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class ChannelRenumberTriggerRewriteTests
{
    private static readonly Guid Device = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static ChannelReferenceRewrite State(string key, string newKey) => new(
        new DeviceReference("automation", Guid.NewGuid(), "trigger", Device, key, null, null, DeviceReferenceKind.StateRead), 3, 4, newKey);

    private static ChannelReferenceRewrite Button(int oldIndex, int newIndex) => new(
        new DeviceReference("automation", Guid.NewGuid(), "trigger", Device, null, null, oldIndex, DeviceReferenceKind.ButtonEvent), oldIndex, newIndex, null);

    [Fact]
    public void A_state_trigger_moves_only_its_key_and_keeps_the_compared_value()
    {
        var rewrite = ChannelRenumberTriggerRewrite.Rewrite(
            $$"""{"deviceId":"{{Device}}","canonicalCapabilityKey":"outlet.channels[3].isOn","toValue":"true"}""", false, Device,
            [State("outlet.channels[3].isOn", "outlet.channels[4].isOn")]);

        var node = JsonNode.Parse(rewrite!.ConfigurationJson)!;
        node["canonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[4].isOn");
        node["toValue"]!.GetValue<string>().Should().Be("true");
        node["deviceId"]!.GetValue<string>().Should().Be(Device.ToString());
        (rewrite.OldKey, rewrite.NewKey).Should().Be(("outlet.channels[3].isOn", "outlet.channels[4].isOn"));
    }

    [Fact]
    public void A_trigger_on_a_channel_the_plan_does_not_move_is_left_alone()
    {
        ChannelRenumberTriggerRewrite.Rewrite($$"""{"deviceId":"{{Device}}","canonicalCapabilityKey":"outlet.channels[1].isOn"}""", false, Device,
            [State("outlet.channels[3].isOn", "outlet.channels[4].isOn")]).Should().BeNull();
    }

    [Fact]
    public void A_trigger_of_another_device_is_left_alone()
    {
        ChannelRenumberTriggerRewrite.Rewrite($$"""{"deviceId":"{{Guid.NewGuid()}}","canonicalCapabilityKey":"outlet.channels[3].isOn"}""", false, Device,
            [State("outlet.channels[3].isOn", "outlet.channels[4].isOn")]).Should().BeNull();
    }

    [Theory]
    [InlineData("3", "4")]
    [InlineData("\"3\"", "\"4\"")]
    public void A_device_event_button_moves_in_the_kind_it_was_written(string written, string expected)
    {
        var rewrite = ChannelRenumberTriggerRewrite.Rewrite($$"""{"deviceId":"{{Device}}","buttonIndex":{{written}}}""", true, Device, [Button(3, 4)]);

        JsonNode.Parse(rewrite!.ConfigurationJson)!["buttonIndex"]!.ToJsonString().Should().Be(expected);
        (rewrite.OldButton, rewrite.NewButton).Should().Be((3, 4));
    }

    [Fact]
    public void A_button_index_on_a_state_trigger_is_not_a_button_reference()
    {
        ChannelRenumberTriggerRewrite.Rewrite($$"""{"deviceId":"{{Device}}","buttonIndex":3}""", false, Device, [Button(3, 4)]).Should().BeNull();
    }
}
