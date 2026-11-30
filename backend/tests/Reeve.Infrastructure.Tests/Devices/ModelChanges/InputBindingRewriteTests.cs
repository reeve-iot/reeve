using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class InputBindingRewriteTests
{
    private static readonly Guid Old = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid New = Guid.Parse("00000000-0000-0000-0000-0000000000a0");

    private static readonly IReadOnlySet<string> Properties = new HashSet<string> { "target", "second" };

    private static CollapsePlan Plan(bool retire = true, params (int? OldChannel, int NewChannel)[] mappings) =>
        new(New, "outlet.channels",
            [new CollapseDevicePlan(Old, [], retire, !retire ? [] : mappings.Select(m => new CollapseChannelMapping(m.OldChannel, m.NewChannel)).ToList())], []);

    private static string Target(Guid device, string key) => $$"""{"deviceId":"{{device:D}}","key":"{{key}}"}""";

    private static (Guid DeviceId, string Key) ReadTarget(JsonNode? binding) =>
        (Guid.Parse(binding!["deviceId"]!.GetValue<string>()), binding["key"]!.GetValue<string>());

    [Fact]
    public void A_property_binding_takes_the_channel_key_of_its_new_channel_and_other_values_survive()
    {
        var rewritten = InputBindingRewrite.Rewrite($$"""{"target":{{Target(Old, "outlet.isOn")}},"level":5,"label":"hall"}""", Properties, Plan(true, (null, 2)));

        var node = JsonNode.Parse(rewritten!)!;
        ReadTarget(node["target"]).Should().Be((New, "outlet.channels[2].isOn"));
        node["target"]!.AsObject().Select(member => member.Key).Should().Equal("deviceId", "key");
        node["level"]!.GetValue<int>().Should().Be(5);
        node["label"]!.GetValue<string>().Should().Be("hall");
    }

    [Fact]
    public void A_property_binding_to_a_channel_of_the_replaced_device_follows_that_channel()
    {
        var rewritten = InputBindingRewrite.Rewrite($$"""{"target":{{Target(Old, "outlet.channels[2].isOn")}}}""", Properties, Plan(true, (2, 1)));

        ReadTarget(JsonNode.Parse(rewritten!)!["target"]).Should().Be((New, "outlet.channels[1].isOn"));
    }

    [Fact]
    public void A_bare_device_binding_stays_on_the_retired_device_because_its_key_is_not_in_the_binding()
    {
        InputBindingRewrite.Rewrite($$"""{"lamp":"{{Old}}","target":{{Target(Other, "outlet.isOn")}}}""", Properties, Plan(true, (null, 2))).Should().BeNull();
    }

    [Theory]
    [InlineData("\"{0}:outlet.isOn\"")]
    [InlineData("\"{0}\"")]
    [InlineData("{{\"deviceId\":\"{0}\"}}")]
    [InlineData("{{\"deviceId\":\"{0}\",\"key\":\"outlet.isOn\",\"channel\":2}}")]
    [InlineData("{{\"deviceId\":\"{0}\",\"key\":\"\"}}")]
    public void A_binding_the_targets_reader_refuses_or_with_no_key_stays_whole(string format)
    {
        InputBindingRewrite.Rewrite("{\"target\":" +string.Format(format, Old) + "}", Properties, Plan(true, (null, 2))).Should().BeNull();
    }

    [Fact]
    public void A_target_that_looks_like_a_property_is_left_alone_unless_the_parameter_is_declared_one()
    {
        InputBindingRewrite.Rewrite($$"""{"note":{{Target(Old, "outlet.isOn")}}}""", Properties, Plan(true, (null, 2))).Should().BeNull();
        InputBindingRewrite.Rewrite($$"""{"target":{{Target(Old, "outlet.isOn")}}}""", new HashSet<string>(), Plan(true, (null, 2))).Should().BeNull();
    }

    [Fact]
    public void A_property_binding_whose_key_has_no_counterpart_stays_whole()
    {
        InputBindingRewrite.Rewrite($$"""{"target":{{Target(Old, "outlet.power.power")}}}""", Properties, Plan(true, (null, 2))).Should().BeNull();
    }

    [Fact]
    public void A_binding_to_another_device_or_a_device_the_collapse_does_not_carry_is_not_touched()
    {
        InputBindingRewrite.Rewrite($$"""{"target":{{Target(Other, "outlet.isOn")}}}""", Properties, Plan(true, (null, 2))).Should().BeNull();
        InputBindingRewrite.Rewrite($$"""{"target":{{Target(Old, "outlet.isOn")}}}""", Properties, Plan(false, (null, 2))).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Input_values_that_are_not_an_object_move_nothing(string? json)
    {
        InputBindingRewrite.Rewrite(json, Properties, Plan(true, (null, 2))).Should().BeNull();
    }

    [Fact]
    public void Every_property_binding_of_one_automation_to_a_replaced_device_moves_in_one_pass()
    {
        var rewritten = InputBindingRewrite.Rewrite($$"""{"target":{{Target(Old, "outlet.isOn")}},"second":{{Target(Old, "outlet.isOn")}}}""",
            Properties, Plan(true, (null, 1)));

        var node = JsonNode.Parse(rewritten!)!;
        ReadTarget(node["target"]).Should().Be((New, "outlet.channels[1].isOn"));
        ReadTarget(node["second"]).Should().Be((New, "outlet.channels[1].isOn"));
    }
}
