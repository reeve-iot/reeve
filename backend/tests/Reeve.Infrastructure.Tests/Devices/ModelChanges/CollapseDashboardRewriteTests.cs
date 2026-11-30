using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseDashboardRewriteTests
{
    private static readonly Guid Old = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid New = Guid.Parse("00000000-0000-0000-0000-0000000000a0");

    private static CollapsePlan Plan(params (int? OldChannel, int NewChannel)[] mappings) =>
        new(New, "outlet.channels",
            [new CollapseDevicePlan(Old, [], true, mappings.Select(m => new CollapseChannelMapping(m.OldChannel, m.NewChannel)).ToList())], []);

    [Fact]
    public void A_device_widget_nested_in_containers_moves_to_the_new_device_with_its_hidden_keys_mapped()
    {
        var json = $$$"""
            {"version":1,"rootContainer":{"children":[{"id":"c","children":[
              {"id":"w","type":"device","deviceId":"{{{Old}}}","hiddenCapabilities":["light.isOn","light.brightness"]}]}]}}
            """;

        var rewritten = CollapseDashboardRewrite.Rewrite(json, Old, Plan((null, 2)));

        var widget = JsonNode.Parse(rewritten!)!["rootContainer"]!["children"]![0]!["children"]![0]!;
        widget["deviceId"]!.GetValue<string>().Should().Be(New.ToString());
        widget["hiddenCapabilities"]!.AsArray().Select(item => item!.GetValue<string>()).Should().Equal("outlet.channels[2].isOn");
        widget["id"]!.GetValue<string>().Should().Be("w");
    }

    [Fact]
    public void A_chart_series_or_another_kind_of_widget_keeps_the_old_device()
    {
        var json = $$$"""
            {"rootContainer":{"children":[
              {"type":"historicalChart","series":[{"deviceId":"{{{Old}}}","metricName":"outlet.power.power"}]},
              {"type":"utility","deviceId":"{{{Old}}}"}]}}
            """;

        CollapseDashboardRewrite.Rewrite(json, Old, Plan((null, 2))).Should().BeNull();
    }

    [Fact]
    public void A_widget_for_another_device_or_a_device_the_plan_carries_nothing_for_is_left_alone()
    {
        var other = Guid.NewGuid();
        var json = $$$"""{"rootContainer":{"children":[{"type":"device","deviceId":"{{{other}}}","hiddenCapabilities":[]}]}}""";

        CollapseDashboardRewrite.Rewrite(json, Old, Plan((null, 2))).Should().BeNull();
        CollapseDashboardRewrite.Rewrite($$$"""{"children":[{"type":"device","deviceId":"{{{Old}}}"}]}""", Old, Plan()).Should().BeNull();
        CollapseDashboardRewrite.Rewrite("not json", Old, Plan((null, 2))).Should().BeNull();
    }

    [Fact]
    public void A_rewrite_keeps_the_layout_fields_of_the_container_it_edits()
    {
        var json = $$$"""
            {"version":1,"rootContainer":{"id":"c","layout":"leaf","flow":"grid","sizes":[],"children":[],"widgets":[
              {"id":"w","type":"device","deviceId":"{{{Old}}}","hiddenCapabilities":[]}]}}
            """;

        var rewritten = CollapseDashboardRewrite.Rewrite(json, Old, Plan((null, 2)));

        var container = JsonNode.Parse(rewritten!)!["rootContainer"]!;
        container["flow"]!.GetValue<string>().Should().Be("grid");
        container["widgets"]![0]!["deviceId"]!.GetValue<string>().Should().Be(New.ToString());
    }
}
