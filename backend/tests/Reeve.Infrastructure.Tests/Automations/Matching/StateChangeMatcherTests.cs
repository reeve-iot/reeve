using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Helpers;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

public sealed class StateChangeMatcherTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 7, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid DeviceId = Guid.NewGuid();

    private static readonly CapabilityAvailabilityDescriptor SwitchDescriptor = DeviceProjection.DeserializeAvailabilityDescriptor(
        JsonDocument.Parse(
            """{"deviceType":0,"capabilities":[{"key":"switch.channels","kind":5,"controllable":true,"label":"Channels","channels":[{"number":0,"label":"Main"}],"channelLabels":[{"index":0,"label":"Main"}]}]}"""))!;

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Theory]
    [InlineData(null, "false", "true", true)]
    [InlineData(null, "true", "true", false)]
    [InlineData(null, "true", "false", false)]
    [InlineData("false", "false", "true", true)]
    [InlineData("false", "true", "true", false)]
    [InlineData("false", "true", "false", false)]
    public void An_edge_is_seen_from_the_replaced_row_alone(string? from, string replaced, string current, bool fires)
    {
        var matcher = Device("sensor.motionDetected", to: "true", from: from);

        Matches(matcher, Motion(bool.Parse(replaced)), Motion(bool.Parse(current))).Should().Be(fires);
    }

    [Theory]
    [InlineData("lt", "20", 21, 19.9, true)]
    [InlineData("lt", "20", 19.9, 15, false)]
    [InlineData("lt", "20", 15, 20.5, false)]
    [InlineData("gt", "22", 25, 24, false)]
    [InlineData("gt", "22", 21, 23, true)]
    [InlineData("gte", "30", 20, 30, true)]
    [InlineData("gte", "30", 30, 36, false)]
    [InlineData("lte", "5", 6, 5, true)]
    [InlineData("ne", "20", 20, 21, true)]
    [InlineData("ne", "20", 21, 22, false)]
    [InlineData("gte", "warm", 5, 30, false)]
    [InlineData(" GT ", "22", 21, 23, true)]
    [InlineData(null, "19.5", 21, 19.9, false)]
    [InlineData(null, "19.5", 19.9, 19.5, true)]
    [InlineData(null, "19.50", 19.9, 19.5, true)]
    public void A_comparison_fires_when_it_starts_holding(string? @operator, string to, double replaced, double current, bool fires)
    {
        var matcher = Device("sensor.temperature", to, @operator: @operator);

        Matches(matcher, Temperature(replaced), Temperature(current)).Should().Be(fires);
    }

    [Fact]
    public void A_from_to_number_reads_the_canonical_text_of_both_values()
    {
        var matcher = Device("sensor.temperature", to: "21.5", from: "20");

        Matches(matcher, Temperature(20), Temperature(21.5)).Should().BeTrue();
        Matches(matcher, Temperature(20.5), Temperature(21.5)).Should().BeFalse();
    }

    [Theory]
    [InlineData("locked", true)]
    [InlineData("jammed", false)]
    public void A_from_value_admits_only_the_edge_out_of_it(string replaced, bool fires)
    {
        var matcher = Device("lock.lockState", to: "unlocked", from: "locked");

        Matches(matcher, Lock(replaced), Lock("unlocked")).Should().Be(fires);
    }

    [Theory]
    [InlineData("7", "007")]
    [InlineData("1.1", "1.10")]
    public void A_text_capability_compares_text_and_not_the_number_it_reads_as(string replaced, string current)
    {
        var matcher = Device("lock.changedBy", to: current);

        Matches(matcher, Lock("locked", replaced), Lock("locked", current)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    public void A_channel_is_read_by_the_same_path_in_both_states(bool replaced, bool current, bool fires)
    {
        var matcher = Device("switch.channels[0].isOn", to: "true");

        Matches(matcher, Switch(replaced), Switch(current), SwitchDescriptor).Should().Be(fires);
    }

    [Fact]
    public void Two_changes_reported_in_a_row_are_each_compared_with_the_row_they_replaced()
    {
        var matcher = Device("sensor.motionDetected", to: "true");
        bool[] reports = [true, false, true, true, false, true];

        var fires = reports.Skip(1).Zip(reports, (current, replaced) => Matches(matcher, Motion(replaced), Motion(current)));

        fires.Should().Equal(false, true, false, false, true);
    }

    [Fact]
    public void The_first_report_a_device_ever_makes_replaces_nothing_and_does_not_fire()
    {
        Matches(Device("sensor.motionDetected", to: "true"), replaced: null, Motion(true)).Should().BeFalse();
    }

    [Fact]
    public void A_replaced_row_that_never_held_the_key_names_no_previous_value()
    {
        Matches(Device("sensor.motionDetected", to: "true"), Motion(null), Motion(true)).Should().BeFalse();
    }

    [Fact]
    public void A_report_without_the_watched_key_does_not_fire()
    {
        Matches(Device("sensor.humidity", to: "55"), Temperature(20), Temperature(21)).Should().BeFalse();
    }

    [Fact]
    public void A_raw_only_report_does_not_fire()
    {
        var report = new DeviceStateSnapshot(DeviceId, "ext", """{"sensor.motionDetected":"true"}""", At);
        var write = DeviceStateWriteBuilder.For(true, Guid.NewGuid(), 2, false, Stored(Motion(false)), descriptor: null);

        Device("sensor.motionDetected", to: "true").Match(report, write).Should().BeNull();
    }

    [Fact]
    public void A_report_that_wrote_no_row_does_not_fire()
    {
        Device("sensor.motionDetected", to: "true").Match(Report(Motion(true)), write: null).Should().BeNull();
    }

    [Fact]
    public void A_report_from_a_source_that_is_not_the_active_one_does_not_fire()
    {
        var write = DeviceStateWriteBuilder.For(false, Guid.NewGuid(), 2, true, Stored(Motion(false)), descriptor: null);

        Device("sensor.motionDetected", to: "true").Match(Report(Motion(true)), write).Should().BeNull();
    }

    [Fact]
    public void A_state_change_carries_neither_payload_nor_interval()
    {
        var match = Device("sensor.motionDetected", to: "true").Match(Report(Motion(true)), Write(Motion(false)));

        match.Should().Be(new TriggerMatch(Payload: null, Interval: null));
    }

    [Theory]
    [InlineData(null, "false", "true", true)]
    [InlineData(null, "false", "false", false)]
    [InlineData(null, "true", "true", false)]
    [InlineData("null", "false", "true", false)]
    [InlineData("false", "false", "true", true)]
    public void A_helper_is_compared_by_the_values_its_event_carries(string? from, string previous, string current, bool fires)
    {
        var matcher = StateChangeMatcher.ForHelper(Config(to: "true", from: from));

        (matcher.Match(Change(previous, current)) is not null).Should().Be(fires);
    }

    [Theory]
    [InlineData("gte", "10", "9", "10", true)]
    [InlineData("gte", "10", "10", "11", false)]
    [InlineData("eq", "10", "9", "10.0", true)]
    public void A_helper_number_is_compared_as_a_number(string @operator, string to, string previous, string current, bool fires)
    {
        var matcher = StateChangeMatcher.ForHelper(Config(to, @operator: @operator));

        (matcher.Match(Change(previous, current)) is not null).Should().Be(fires);
    }

    [Theory]
    [InlineData("zażółć", "pochmurno")]
    [InlineData("R&B", "<jazz>")]
    public void A_helper_text_matches_however_the_helper_escaped_it(string target, string other)
    {
        var matcher = StateChangeMatcher.ForHelper(Config(to: $"\"{target}\"", from: $"\"{other}\""));

        matcher.Match(Change(HelperJsonText.Write(other), HelperJsonText.Write(target))).Should().NotBeNull();
    }

    [Theory]
    [InlineData("greater", null)]
    [InlineData("gt", "20")]
    public void An_operator_that_can_never_hold_is_refused(string @operator, string? from)
    {
        var parse = () => Device("sensor.temperature", to: "20", from: from, @operator: @operator);

        parse.Should().Throw<FormatException>().WithMessage($"*{@operator}*");
    }

    [Fact]
    public void A_device_trigger_without_a_canonical_key_is_refused()
    {
        var parse = () => StateChangeMatcher.ForDevice(new Dictionary<string, string> { ["capabilityKey"] = "state", ["toValue"] = "ON" });

        parse.Should().Throw<FormatException>().WithMessage("*canonicalCapabilityKey*");
    }

    private static StateChangeMatcher Device(string key, string to, string? from = null, string? @operator = null)
    {
        var config = Config(to, from, @operator);
        config["canonicalCapabilityKey"] = key;
        return StateChangeMatcher.ForDevice(config);
    }

    private static Dictionary<string, string> Config(string to, string? from = null, string? @operator = null)
    {
        var config = new Dictionary<string, string> { ["toValue"] = to };
        if (from is not null) config["fromValue"] = from;
        if (@operator is not null) config["operator"] = @operator;
        return config;
    }

    private static bool Matches(
        StateChangeMatcher matcher, CanonicalDevice? replaced, CanonicalDevice current, CapabilityAvailabilityDescriptor? descriptor = null) =>
        matcher.Match(Report(current, descriptor), Write(replaced, descriptor)) is not null;

    private static DeviceStateSnapshot Report(CanonicalDevice state, CapabilityAvailabilityDescriptor? descriptor = null) =>
        new(DeviceId, "ext", "{}", At, SourceTimestampUtc: At)
        {
            CanonicalState = CanonicalCapabilityValueReader.BuildAll(CanonicalDeviceStateReader.From(state), descriptor),
        };

    private static DeviceStateWrite? Write(CanonicalDevice? replaced, CapabilityAvailabilityDescriptor? descriptor = null) =>
        DeviceStateWriteBuilder.For(true, Guid.NewGuid(), 2, true, replaced is null ? null : Stored(replaced), descriptor);

    private static string Stored(CanonicalDevice state) => JsonSerializer.Serialize(state, state.GetType(), SinkOptions);

    private static SensorDevice Motion(bool? motion) => new(DeviceId, "ext", "Radar", Online: true, At, MotionDetected: motion);

    private static SensorDevice Temperature(double celsius) => new(DeviceId, "ext", "Thermometer", Online: true, At, Temperature: celsius);

    private static LockDevice Lock(string state, string? changedBy = null) =>
        new(DeviceId, "ext", "Front door", Online: true, At, LockState: state, ChangedBy: changedBy);

    private static SwitchDevice Switch(bool isOn) =>
        new(DeviceId, "ext", "Wall switch", Online: true, At, Channels: [new SwitchChannel(0, IsOn: isOn, Label: "Main")]);

    private static HelperEventState Change(string previous, string current) =>
        new("helper", "helper:x", "value", previous, current, "test_helper", AttachedToLogicalDeviceId: null);
}
