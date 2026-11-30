using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CanonicalChannelsTests
{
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

    [Fact]
    public void GetCanonicalChannels_uses_descriptor_labels_and_reads_each_gang_isOn()
    {
        var entry = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
        };
        var state = State(("switch.channels[0].isOn", true), ("switch.channels[1].isOn", false));

        var result = CanonicalChannels.GetCanonicalChannels(entry, state);

        result.Should().Equal(
            new CanonicalChannel(0, "Left", true, true),
            new CanonicalChannel(1, "Right", false, true));
    }

    [Fact]
    public void GetCanonicalChannels_keeps_descriptor_declaration_order()
    {
        var entry = new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(20, "third", "Third"), new ChannelDeclaration(4, "first", "First"), new ChannelDeclaration(9, "second", "Second")],
        };
        var state = State(
            ("outlet.channels[4].isOn", false),
            ("outlet.channels[9].isOn", true),
            ("outlet.channels[20].isOn", true));

        var result = CanonicalChannels.GetCanonicalChannels(entry, state);

        result.Select(channel => channel.Index).Should().Equal(20, 4, 9);
        result.Select(channel => channel.Label).Should().Equal("Third", "First", "Second");
    }

    [Fact]
    public void GetCanonicalChannels_returns_empty_when_descriptor_has_no_channels_even_if_state_has_channel_keys()
    {
        var entry = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels");
        var state = State(("switch.channels[0].isOn", false), ("switch.channels[1].isOn", true));

        var result = CanonicalChannels.GetCanonicalChannels(entry, state);

        result.Should().BeEmpty();
    }

    [Fact]
    public void GetCanonicalChannels_treats_missing_or_non_toggle_gang_value_as_off()
    {
        var entry = new CapabilityAvailability(
            "switch.channels", CapabilityKind.Channel, Controllable: true, "Channels",
            ChannelLabels: [new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right")]);
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["switch.channels[1].isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 1),
        };

        var result = CanonicalChannels.GetCanonicalChannels(entry, map);

        result.Should().NotBeEmpty().And.OnlyContain(channel => channel.IsOn == false);
    }

    [Fact]
    public void GetCanonicalChannels_returns_empty_when_entry_is_null()
    {
        CanonicalChannels.GetCanonicalChannels(null, State(("switch.channels[0].isOn", true)))
            .Should().BeEmpty();
    }

    [Fact]
    public void GetCanonicalChannels_uses_channel_labels_when_declarations_are_missing()
    {
        var entry = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels",
            ChannelLabels: [new ChannelLabel(7, "Labelled")]);

        CanonicalChannels.GetCanonicalChannels(entry, State(("switch.channels[7].isOn", true)))
            .Should().ContainSingle().Which.Should().Be(new CanonicalChannel(7, "Labelled", true, true));
    }

    [Fact]
    public void GetCanonicalChannels_declarations_win_over_channel_labels_and_keep_non_controllable_metadata()
    {
        var entry = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels",
            ChannelLabels: [new ChannelLabel(0, "Old")])
        {
            Channels = [new ChannelDeclaration(12, "stable", "Current", Controllable: false)],
        };

        CanonicalChannels.GetCanonicalChannels(entry, State(("switch.channels[12].isOn", true)))
            .Should().ContainSingle().Which.Should().Be(new CanonicalChannel(12, "Current", true, false));
    }
}
