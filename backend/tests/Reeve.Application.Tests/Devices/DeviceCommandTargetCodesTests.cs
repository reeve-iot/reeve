using AwesomeAssertions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices;

public sealed class DeviceCommandTargetCodesTests
{
    private const string Missing = "device.capability.missing";
    private const string ChannelMissing = "device.channel.missing";
    private const string Unsupported = "device.target.unsupported-by-source";
    private const string ReadOnly = "device.capability.controllability-lost";
    private const string KindChanged = "device.capability.kind-changed";
    private const string OutOfDomain = "device.capability.value-domain-changed";

    [Fact]
    public void A_controllable_target_on_the_commanded_source_has_no_code()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn")), [], "light.isOn").Should().BeNull();
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(true, 0)), [], "switch.channels[0].isOn").Should().BeNull();
    }

    [Fact]
    public void A_capability_no_source_declares_is_missing()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn")), [Descriptor()], "light.brightness")
            .Should().Be(Missing);
    }

    [Fact]
    public void A_channel_no_source_declares_is_a_missing_channel()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(true, 0)), [Descriptor(Channels(true, 0, 1))], "switch.channels[2].isOn")
            .Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_channel_whose_list_capability_is_absent_is_a_missing_channel()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn")), [], "switch.channels[0].isOn")
            .Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_list_capability_of_another_kind_hides_the_channel()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("switch.channels")), [], "switch.channels[0].isOn")
            .Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_list_of_another_kind_hides_the_channel_even_when_it_declares_numbers()
    {
        var wrongKind = Toggle("switch.channels") with { Channels = [new ChannelDeclaration(0, "a", "A", true)] };

        DeviceCommandTargetCodes.Decide(Descriptor(wrongKind), [], "switch.channels[0].isOn").Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_source_without_a_descriptor_resolves_nothing()
    {
        DeviceCommandTargetCodes.Decide(null, [null], "light.isOn").Should().Be(Missing);
        DeviceCommandTargetCodes.Decide(null, [null], "switch.channels[0].isOn").Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_capability_only_another_source_has_is_unsupported_by_the_commanded_source()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [Descriptor(Toggle("light.isOn"))], "light.isOn").Should().Be(Unsupported);
        DeviceCommandTargetCodes.Decide(null, [Descriptor(Toggle("light.isOn"))], "light.isOn").Should().Be(Unsupported);
    }

    [Fact]
    public void A_channel_only_another_source_declares_is_unsupported_by_the_commanded_source()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(true, 0)), [null, Descriptor(Channels(true, 0, 1))], "switch.channels[1].isOn")
            .Should().Be(Unsupported);
    }

    [Fact]
    public void A_source_with_no_descriptor_is_not_a_source_that_has_the_target()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [null], "light.isOn").Should().Be(Missing);
    }

    [Fact]
    public void A_write_to_a_read_only_capability_is_refused_as_controllability_lost()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn", controllable: false)), [], "light.isOn").Should().Be(ReadOnly);
    }

    [Fact]
    public void A_write_to_a_read_only_channel_or_channel_list_is_controllability_lost()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(true, 0) with { Channels = [new ChannelDeclaration(0, "a", "A", false)] }), [], "switch.channels[0].isOn")
            .Should().Be(ReadOnly);
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(false, 0)), [], "switch.channels[0].isOn").Should().Be(ReadOnly);
    }

    [Fact]
    public void A_target_read_only_on_the_commanded_source_but_controllable_on_another_is_unsupported_by_the_commanded_source()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn", controllable: false)), [Descriptor(Toggle("light.isOn"))], "light.isOn")
            .Should().Be(Unsupported);
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(false, 0)), [Descriptor(Channels(true, 0))], "switch.channels[0].isOn")
            .Should().Be(Unsupported);
    }

    [Fact]
    public void A_target_read_only_on_every_source_is_controllability_lost()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn", controllable: false)), [Descriptor(Toggle("light.isOn", controllable: false))], "light.isOn")
            .Should().Be(ReadOnly);
    }

    [Fact]
    public void A_read_only_target_elsewhere_outranks_a_missing_one_here()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [Descriptor(Toggle("light.isOn", controllable: false))], "light.isOn")
            .Should().Be(ReadOnly);
    }

    [Fact]
    public void A_value_outside_the_domain_of_a_resolving_target_is_value_domain_changed()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn")), [], "light.isOn", valueFits: _ => false).Should().Be(OutOfDomain);
    }

    [Fact]
    public void A_value_every_source_accepts_passes()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn")), [Descriptor(Toggle("light.isOn"))], "light.isOn", valueFits: _ => true).Should().BeNull();
    }

    [Fact]
    public void A_value_outside_the_commanded_sources_domain_that_another_source_accepts_is_unsupported_by_the_commanded_source()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Number(max: 10)), [Descriptor(Number(max: 100))], "light.brightness", valueFits: FitsBelow50)
            .Should().Be(Unsupported);
    }

    [Fact]
    public void A_value_outside_every_sources_domain_is_value_domain_changed()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Number(max: 10)), [Descriptor(Number(max: 20))], "light.brightness", valueFits: FitsBelow50)
            .Should().Be(OutOfDomain);
    }

    [Fact]
    public void A_source_that_has_the_target_but_not_the_value_is_closer_than_one_lacking_the_target()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [Descriptor(Number(max: 10))], "light.brightness", valueFits: FitsBelow50)
            .Should().Be(OutOfDomain);
    }

    [Fact]
    public void A_source_lacking_the_target_does_not_outrank_a_value_the_commanded_source_rejects()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Number(max: 10)), [Descriptor()], "light.brightness", valueFits: FitsBelow50)
            .Should().Be(OutOfDomain);
    }

    [Fact]
    public void Read_only_outranks_a_rejected_value_whichever_source_each_belongs_to()
    {
        var readOnly = Descriptor(Number(max: 100) with { Controllable = false });

        DeviceCommandTargetCodes.Decide(Descriptor(Number(max: 10)), [readOnly], "light.brightness", valueFits: FitsBelow50)
            .Should().Be(ReadOnly);
        DeviceCommandTargetCodes.Decide(readOnly, [Descriptor(Number(max: 10))], "light.brightness", valueFits: FitsBelow50)
            .Should().Be(ReadOnly);
    }

    [Fact]
    public void Read_only_outranks_a_rejected_value_and_a_missing_target_across_three_sources()
    {
        var readOnly = Descriptor(Number(max: 100) with { Controllable = false });
        var rejects = Descriptor(Number(max: 10));
        var lacks = Descriptor();

        DeviceCommandTargetCodes.Decide(lacks, [readOnly, rejects], "light.brightness", valueFits: FitsBelow50).Should().Be(ReadOnly);
        DeviceCommandTargetCodes.Decide(rejects, [lacks, readOnly], "light.brightness", valueFits: FitsBelow50).Should().Be(ReadOnly);
        DeviceCommandTargetCodes.Decide(lacks, [rejects], "light.brightness", valueFits: FitsBelow50).Should().Be(OutOfDomain);
    }

    [Fact]
    public void A_rejected_value_on_one_source_outranks_a_changed_kind_on_another_whichever_is_commanded()
    {
        var kindChanged = Descriptor(new CapabilityAvailability("light.brightness", CapabilityKind.Toggle, true, "Brightness"));
        var rejects = Descriptor(Number(max: 10));

        DeviceCommandTargetCodes.Decide(kindChanged, [rejects], "light.brightness", valueFits: FitsBelow50).Should().Be(OutOfDomain);
        DeviceCommandTargetCodes.Decide(rejects, [kindChanged], "light.brightness", valueFits: FitsBelow50).Should().Be(OutOfDomain);
    }

    [Fact]
    public void A_target_failure_outranks_an_out_of_domain_value()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [], "light.isOn", valueFits: _ => false).Should().Be(Missing);
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn", controllable: false)), [], "light.isOn", valueFits: _ => false).Should().Be(ReadOnly);
    }

    [Fact]
    public void A_channel_missing_here_but_read_only_elsewhere_is_controllability_lost()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [Descriptor(Channels(false, 0))], "switch.channels[0].isOn").Should().Be(ReadOnly);
    }

    [Fact]
    public void A_channel_list_declaring_no_numbers_has_no_channel()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Channels(true)), [], "switch.channels[0].isOn").Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_channel_declared_only_through_channel_labels_is_controllable()
    {
        var labelled = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            ChannelLabels = [new ChannelLabel(0, "Left")],
        };

        DeviceCommandTargetCodes.Decide(Descriptor(labelled), [], "switch.channels[0].isOn").Should().BeNull();
    }

    [Fact]
    public void A_channel_list_key_differing_only_in_case_is_not_the_list()
    {
        var shouting = Channels(true, 0) with { Key = "SWITCH.CHANNELS" };

        DeviceCommandTargetCodes.Decide(Descriptor(shouting), [], "switch.channels[0].isOn").Should().Be(ChannelMissing);
    }

    [Fact]
    public void A_refusal_naming_a_capability_whose_kind_changed_says_kind_changed()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Number(max: 10) with { Key = "light.isOn" }), [], "light.isOn").Should().Be(KindChanged);
    }

    [Fact]
    public void A_refusal_for_a_changed_kind_that_is_also_read_only_names_the_kind()
    {
        var changedAndReadOnly = new CapabilityAvailability("light.isOn", CapabilityKind.Number, false, "On");

        DeviceCommandTargetCodes.Decide(Descriptor(changedAndReadOnly), [], "light.isOn").Should().Be(KindChanged);
    }

    [Fact]
    public void A_read_only_target_elsewhere_outranks_a_changed_kind_here()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Number, true, "On")),
            [Descriptor(Toggle("light.isOn", controllable: false))], "light.isOn").Should().Be(ReadOnly);
    }

    [Fact]
    public void A_changed_kind_here_outranks_a_missing_target_elsewhere()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(), [Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Number, true, "On"))], "light.isOn")
            .Should().Be(KindChanged);
    }

    [Fact]
    public void A_changed_kind_here_is_rescued_by_a_source_that_resolves_the_target()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(new CapabilityAvailability("light.isOn", CapabilityKind.Number, true, "On")),
            [Descriptor(Toggle("light.isOn"))], "light.isOn").Should().Be(Unsupported);
    }

    [Fact]
    public void A_write_to_a_channel_of_a_read_only_list_is_controllability_lost_whatever_the_channel_declares()
    {
        var channelSaysControllable = Channels(false, 0) with { Channels = [new ChannelDeclaration(0, "a", "A", true)] };

        DeviceCommandTargetCodes.Decide(Descriptor(channelSaysControllable), [], "switch.channels[0].isOn").Should().Be(ReadOnly);
    }

    [Fact]
    public void Keys_are_matched_exactly_as_command_validation_matches_them()
    {
        DeviceCommandTargetCodes.Decide(Descriptor(Toggle("light.isOn")), [], "LIGHT.ISON").Should().Be(Missing);
    }

    private static bool FitsBelow50(CapabilityAvailability capability) => capability.Max is not double max || max >= 50;

    private static CapabilityAvailability Number(double max) =>
        new("light.brightness", CapabilityKind.Number, true, "Brightness", Max: max);

    private static CapabilityAvailability Toggle(string key, bool controllable = true) =>
        new(key, CapabilityKind.Toggle, controllable, key);

    private static CapabilityAvailability Channels(bool controllable, params int[] numbers) =>
        new("switch.channels", CapabilityKind.Channel, controllable, "Channels")
        {
            Channels = numbers.Select(number => new ChannelDeclaration(number, $"s{number}", $"Ch {number}", true)).ToArray(),
        };

    private static CapabilityAvailabilityDescriptor Descriptor(params CapabilityAvailability[] capabilities) =>
        new(Reeve.Contracts.Devices.Canonical.DeviceType.Light, capabilities);
}
