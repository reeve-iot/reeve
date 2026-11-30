using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttTopicHelpersTests
{
    [Theory]
    [InlineData(false, null, 1883)]
    [InlineData(true, null, 8883)]
    [InlineData(false, 1884, 1884)]
    [InlineData(true, 1884, 1884)]
    public void ResolveBroker_defaults_the_port_by_tls_and_keeps_an_explicit_one(bool useTls, int? port, int expected)
    {
        var options = new MqttConnectionOptions("events", UseTls: useTls, Host: "broker.local", Port: port);

        MqttTopicHelpers.ResolveBroker(options).Should().Be(("broker.local", expected));
    }

    [Fact]
    public void BuildClientId_is_distinct_per_replica_for_the_same_instance()
    {
        var instanceId = Guid.NewGuid();

        var a = MqttTopicHelpers.BuildClientId("replica-a", instanceId, "events");
        var b = MqttTopicHelpers.BuildClientId("replica-b", instanceId, "events");

        a.Should().NotBe(b, because: "distinct replicas must derive distinct client-ids to avoid takeover thrash");
    }

    [Fact]
    public void BuildClientId_is_distinct_per_role_for_the_same_replica_and_instance()
    {
        var instanceId = Guid.NewGuid();

        var subscribe = MqttTopicHelpers.BuildClientId("replica-a", instanceId, "wasm-driver-acme.driver");
        var publish = MqttTopicHelpers.BuildClientId("replica-a", instanceId, $"wasm-{instanceId:N}");

        subscribe.Should().NotBe(publish,
            because: "an instance holding two sessions would otherwise evict one with the other on every connect");
    }

    [Fact]
    public void BuildSubscribeFilter_shared_wraps_in_share_group_named_for_role()
    {
        var wire = MqttTopicHelpers.BuildSubscribeFilter(MqttConsumeMode.SharedAcrossReplicas, "z2m", "zigbee2mqtt/+");

        wire.Should().Be("$share/reeve-z2m/zigbee2mqtt/+");
    }

    [Fact]
    public void BuildSubscribeFilter_broadcast_leaves_filter_unchanged()
    {
        var wire = MqttTopicHelpers.BuildSubscribeFilter(MqttConsumeMode.Broadcast, "z2m", "zigbee2mqtt/bridge/devices");

        wire.Should().Be("zigbee2mqtt/bridge/devices");
    }

    [Theory]
    [InlineData(MqttReliability.AtMostOnce, 0)]
    [InlineData(MqttReliability.AtLeastOnce, 1)]
    [InlineData(MqttReliability.ExactlyOnce, 2)]
    public void ToQosLevel_maps_reliability_to_the_wire_qos_number(MqttReliability reliability, int expected)
    {
        MqttTopicHelpers.ToQosLevel(reliability).Should().Be(expected);
    }

    [Theory]
    [InlineData("zigbee2mqtt/kitchen", "zigbee2mqtt/kitchen", true)]
    [InlineData("zigbee2mqtt/kitchen", "zigbee2mqtt/bedroom", false)]
    [InlineData("zigbee2mqtt/+", "zigbee2mqtt/kitchen", true)]
    [InlineData("zigbee2mqtt/+", "zigbee2mqtt/kitchen/availability", false)]
    [InlineData("zigbee2mqtt/+/availability", "zigbee2mqtt/kitchen/availability", true)]
    [InlineData("zigbee2mqtt/+/availability", "zigbee2mqtt/kitchen/state", false)]
    [InlineData("zigbee2mqtt/#", "zigbee2mqtt/kitchen", true)]
    [InlineData("zigbee2mqtt/#", "zigbee2mqtt/kitchen/availability", true)]
    [InlineData("zigbee2mqtt/#", "zigbee2mqtt", true)]
    [InlineData("zigbee2mqtt/#", "other/kitchen", false)]
    [InlineData("a/#/b", "a/x/b", false)]
    [InlineData("zigbee2mqtt/kitchen", "zigbee2mqtt/kitchen/state", false)]
    public void TopicMatches_implements_mqtt_wildcard_semantics(string filter, string topic, bool expected)
    {
        MqttTopicHelpers.TopicMatches(filter, topic).Should().Be(expected);
    }

    [Fact]
    public void TopicMatches_routes_via_the_shared_wire_form_too()
    {
        var shared = MqttTopicHelpers.BuildSubscribeFilter(MqttConsumeMode.SharedAcrossReplicas, "z2m", "zigbee2mqtt/+");

        MqttTopicHelpers.TopicMatches(shared, "zigbee2mqtt/kitchen").Should().BeTrue();
        MqttTopicHelpers.StripSharePrefix(shared).Should().Be("zigbee2mqtt/+");
    }

    [Fact]
    public void TopicMatches_does_not_let_wildcards_capture_the_dollar_system_level()
    {
        MqttTopicHelpers.TopicMatches("+/x", "$SYS/x").Should().BeFalse();
        MqttTopicHelpers.TopicMatches("#", "$SYS/broker/uptime").Should().BeFalse();
    }

    [Fact]
    public void TopicMatches_returns_false_for_null_filter_or_topic()
    {
        MqttTopicHelpers.TopicMatches(null!, "a/b").Should().BeFalse();
        MqttTopicHelpers.TopicMatches("#", null!).Should().BeFalse();
    }

    [Fact]
    public void Span_matcher_agrees_with_the_previous_matcher_for_topic_level_edges()
    {
        var cases = from filter in new[] { "#", "+", "a/#", "a/+", "a/+/c", "a/+/+/d", "a//b", "a/", "+/x", "#/$SYS", "$SYS/#", "é/+/猫", "$share/group/a/+" }
                    from topic in new[] { "", "a", "a/", "a//b", "a/b", "a/b/c", "a/x/y/d", "$SYS/x", "$SYS/broker/uptime", "x", "é/值/猫", "é//猫" }
                    select (filter, topic);

        foreach (var (filter, topic) in cases)
        {
            var levels = MqttTopicHelpers.StripSharePrefix(filter).Split('/');
            MqttTopicHelpers.TopicMatches(levels, topic.AsSpan()).Should().Be(PreviousTopicMatches(filter, topic),
                $"filter '{filter}' and topic '{topic}'");
        }
    }

    private static bool PreviousTopicMatches(string topicFilter, string topic)
    {
        if (topicFilter is null || topic is null) return false;
        topicFilter = MqttTopicHelpers.StripSharePrefix(topicFilter);
        var filterLevels = topicFilter.Split('/');
        var topicLevels = topic.Split('/');
        for (var i = 0; i < filterLevels.Length; i++)
        {
            var f = filterLevels[i];
            if (f == "#")
            {
                if (i != filterLevels.Length - 1) return false;
                if (i == 0 && topicLevels.Length > 0 && topicLevels[0].StartsWith('$')) return false;
                return true;
            }
            if (i >= topicLevels.Length) return false;
            if (f == "+")
            {
                if (i == 0 && topicLevels[0].StartsWith('$')) return false;
                continue;
            }
            if (!string.Equals(f, topicLevels[i], StringComparison.Ordinal)) return false;
        }
        return filterLevels.Length == topicLevels.Length;
    }
}
