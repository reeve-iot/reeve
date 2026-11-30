using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class DeviceControlGangsTests
{
    private static readonly Guid DeviceId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(
        params (string Key, bool IsOn)[] gangs)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, isOn) in gangs)
        {
            map[key] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: isOn);
        }

        return map;
    }

    private static CapabilityAvailabilityDescriptor Descriptor(
        DeviceType deviceType,
        params CapabilityAvailability[] capabilities) =>
        new(deviceType, capabilities);

    private static CapabilityAvailability Channels(string key, params ChannelLabel[] labels) =>
        new(key, CapabilityKind.Channel, Controllable: true, "Channels", ChannelLabels: labels);

    private static IReadOnlyList<DeviceControlGang> Resolve(
        string deviceType,
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState) =>
        DeviceControlGangs.Resolve(DeviceId, deviceType, "Kitchen socket", "Kitchen", descriptor, canonicalState);

    [Fact]
    public void Resolve_fans_out_a_single_gang_switch_at_its_real_one_based_index()
    {
        var descriptor = Descriptor(DeviceType.Switch, Channels("switch.channels", new ChannelLabel(1, "State")));
        var state = State(("switch.channels[1].isOn", true));

        var gangs = Resolve("switch", descriptor, state);

        gangs.Should().ContainSingle();
        gangs[0].Index.Should().Be(1);
        gangs[0].ControlId.Should().Be($"{DeviceId}:ch1");
        gangs[0].IsOn.Should().BeTrue();
    }

    [Fact]
    public void Resolve_keeps_the_device_identity_on_a_single_gang_tile()
    {
        var descriptor = Descriptor(DeviceType.Outlet, Channels("outlet.channels", new ChannelLabel(1, "State")));

        var gangs = Resolve("outlet", descriptor, State(("outlet.channels[1].isOn", false)));

        gangs[0].Title.Should().Be("Kitchen socket");
        gangs[0].Subtitle.Should().Be("Kitchen");
    }

    [Fact]
    public void Resolve_never_reads_gang_state_from_index_zero()
    {
        var descriptor = Descriptor(DeviceType.Switch, Channels("switch.channels", new ChannelLabel(1, "State")));
        var state = State(("switch.channels[0].isOn", true), ("switch.channels[1].isOn", false));

        var gangs = Resolve("switch", descriptor, state);

        gangs.Should().ContainSingle();
        gangs[0].IsOn.Should().BeFalse();
    }

    [Fact]
    public void Resolve_does_not_invent_gangs_from_state_keys_when_the_descriptor_omits_channels()
    {
        var descriptor = Descriptor(
            DeviceType.Switch,
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels"));
        var state = State(("switch.channels[1].isOn", true));

        var gangs = Resolve("switch", descriptor, state);

        gangs.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_fans_out_every_gang_of_a_multi_gang_outlet()
    {
        var descriptor = Descriptor(
            DeviceType.Outlet,
            Channels("outlet.channels", new ChannelLabel(1, "Left"), new ChannelLabel(2, "Right")));
        var state = State(("outlet.channels[1].isOn", true), ("outlet.channels[2].isOn", false));

        var gangs = Resolve("outlet", descriptor, state);

        gangs.Select(gang => gang.ControlId).Should().Equal($"{DeviceId}:ch1", $"{DeviceId}:ch2");
        gangs.Select(gang => gang.IsOn).Should().Equal(true, false);
    }

    [Fact]
    public void Resolve_titles_multi_gang_tiles_by_the_gang_label_under_the_device_name()
    {
        var descriptor = Descriptor(
            DeviceType.Outlet,
            Channels("outlet.channels", new ChannelLabel(1, "Left"), new ChannelLabel(2, "Right")));

        var gangs = Resolve("outlet", descriptor, State());

        gangs.Select(gang => gang.Title).Should().Equal("Left", "Right");
        gangs.Select(gang => gang.Subtitle).Should().Equal("Kitchen socket", "Kitchen socket");
    }

    [Theory]
    [InlineData("light")]
    [InlineData("fan")]
    [InlineData("lock")]
    [InlineData("climate")]
    [InlineData("cover")]
    public void Resolve_returns_no_gangs_for_a_non_channel_device_type(string deviceType)
    {
        var gangs = Resolve(deviceType, Descriptor(DeviceType.Light), State(("light.isOn", true)));

        gangs.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_returns_no_gangs_for_a_switch_whose_descriptor_is_missing()
    {
        var gangs = Resolve("switch", descriptor: null, canonicalState: State(("switch.channels[1].isOn", true)));

        gangs.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_returns_no_gangs_when_no_channel_index_can_be_resolved()
    {
        var descriptor = Descriptor(
            DeviceType.Switch,
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels"));

        var gangs = Resolve("switch", descriptor, State(("switch.someOtherThing", true)));

        gangs.Should().BeEmpty();
    }

    [Theory]
    [InlineData("switch", true)]
    [InlineData("outlet", true)]
    [InlineData("Switch", true)]
    [InlineData("OUTLET", true)]
    [InlineData("light", false)]
    [InlineData("fan", false)]
    [InlineData("lock", false)]
    [InlineData("", false)]
    public void IsChannelDeviceType_matches_only_switch_and_outlet(string deviceType, bool expected)
    {
        DeviceControlGangs.IsChannelDeviceType(deviceType).Should().Be(expected);
    }

    [Theory]
    [InlineData("switch", 1, "switch.channels[1].isOn")]
    [InlineData("outlet", 2, "outlet.channels[2].isOn")]
    [InlineData("switch", 0, "switch.channels[0].isOn")]
    public void ResolveChannelToggleKey_addresses_the_gang_the_control_id_named(
        string deviceType, int channelIndex, string expected)
    {
        DeviceControlGangs.ResolveChannelToggleKey(deviceType, channelIndex).Should().Be(expected);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("outlet")]
    public void ResolveChannelToggleKey_refuses_to_default_a_missing_gang_index_to_zero(string deviceType)
    {
        DeviceControlGangs.ResolveChannelToggleKey(deviceType, channelIndex: null).Should().BeNull();
    }

    [Fact]
    public void ResolveChannelToggleKey_returns_null_for_a_non_channel_device_type()
    {
        DeviceControlGangs.ResolveChannelToggleKey("light", 1).Should().BeNull();
    }

    [Fact]
    public void TryParseControlId_round_trips_a_per_gang_id()
    {
        DeviceControlGangs.TryParseControlId($"{DeviceId}:ch2", out var deviceId, out var channelIndex)
            .Should().BeTrue();

        deviceId.Should().Be(DeviceId);
        channelIndex.Should().Be(2);
    }

    [Fact]
    public void TryParseControlId_accepts_a_bare_device_id_with_no_gang()
    {
        DeviceControlGangs.TryParseControlId(DeviceId.ToString(), out var deviceId, out var channelIndex)
            .Should().BeTrue();

        deviceId.Should().Be(DeviceId);
        channelIndex.Should().BeNull();
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("not-a-guid:ch1")]
    public void TryParseControlId_rejects_an_unparseable_id(string controlId)
    {
        DeviceControlGangs.TryParseControlId(controlId, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void FormatControlId_matches_what_TryParseControlId_reads_back()
    {
        var controlId = DeviceControlGangs.FormatControlId(DeviceId, 1);

        DeviceControlGangs.TryParseControlId(controlId, out var deviceId, out var channelIndex).Should().BeTrue();
        deviceId.Should().Be(DeviceId);
        channelIndex.Should().Be(1);
    }
}
