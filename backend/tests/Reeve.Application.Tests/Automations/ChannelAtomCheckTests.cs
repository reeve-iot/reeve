using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Application.Tests.Automations;

public sealed class ChannelAtomCheckTests
{
    private static readonly Guid Device = Guid.NewGuid();

    private static PortTerm Term(string text) => PortTerm.Parse(text, PortTermGrammar.Document);

    private static IReadOnlyList<string> Codes(string atom, string key, WorkflowValidationPhase phase = WorkflowValidationPhase.Save, DeviceType? device = null)
    {
        PropertyTargetCheck.TryReadSiteTerm(atom, out var argument, out _, out var channel).Should().BeTrue();
        return [.. PropertyTargetCheck.Judge(new PropertyRef(Device, key), argument, phase, device, channel).Select(r => r.Code)];
    }

    [Theory]
    [InlineData("OutletChannel", "OutletChannel", false, "Boolean")]
    [InlineData("SwitchChannel?", "SwitchChannel", true, "Boolean")]
    public void A_channel_atom_site_reads_as_a_boolean_property_site_and_names_its_atom(string term, string atom, bool nullable, string argument)
    {
        PropertyTargetCheck.TryReadSiteTerm(term, out var read, out var readNullable, out var channel).Should().BeTrue();

        read.ToString().Should().Be(argument);
        readNullable.Should().Be(nullable);
        channel!.Name.Should().Be(atom);
    }

    [Theory]
    [InlineData("Property<Boolean>")]
    [InlineData("Device")]
    [InlineData("Collection<OutletChannel>")]
    [InlineData("outletchannel")]
    [InlineData("OutletChannels")]
    [InlineData(null)]
    public void A_term_other_than_a_channel_atom_names_no_channel(string? term)
    {
        PropertyTargetCheck.TryReadSiteTerm(term, out _, out _, out var channel);

        channel.Should().BeNull();
    }

    [Theory]
    [InlineData("OutletChannel", "outlet.channels[1].isOn", DeviceType.Outlet)]
    [InlineData("OutletChannel", "outlet.channels[12].isOn", null)]
    [InlineData("SwitchChannel", "switch.channels[2].isOn", DeviceType.Switch)]
    public void A_member_of_the_atoms_channel_list_passes_in_every_phase(string atom, string key, DeviceType? device)
    {
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
            Codes(atom, key, phase, device).Should().BeEmpty();
    }

    [Theory]
    [InlineData("OutletChannel", "switch.channels[1].isOn")]
    [InlineData("SwitchChannel", "outlet.channels[1].isOn")]
    [InlineData("OutletChannel", "outlet.backlight")]
    [InlineData("SwitchChannel", "switch.backlight")]
    [InlineData("OutletChannel", "light.isOn")]
    [InlineData("OutletChannel", "outlet.channels")]
    [InlineData("OutletChannel", "scenecontroller.channels[1].isOn")]
    [InlineData("SwitchChannel", "nope")]
    public void A_boolean_key_outside_the_atoms_channel_list_is_not_in_its_catalogue_whatever_the_device(string atom, string key)
    {
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
        foreach (var device in new DeviceType?[] { DeviceType.Outlet, DeviceType.Unknown, null })
            Codes(atom, key, phase, device).Should().Contain("property.key-not-in-catalogue");
    }

    [Theory]
    [InlineData("OutletChannel", "light.brightness")]
    [InlineData("SwitchChannel", "light.effect")]
    [InlineData("OutletChannel", "vacuum.selectedAreas")]
    public void A_key_giving_another_term_than_boolean_is_a_type_mismatch(string atom, string key)
    {
        Codes(atom, key).Should().Equal("property.type-mismatch");
    }

    [Fact]
    public void A_type_mismatch_on_a_channel_site_names_the_atom_not_a_plain_property()
    {
        PropertyTargetCheck.TryReadSiteTerm("OutletChannel", out var argument, out _, out var channel);

        var refusal = PropertyTargetCheck.Judge(new PropertyRef(Device, "light.brightness"), argument, WorkflowValidationPhase.Save, null, channel)
            .Should().ContainSingle().Subject;

        refusal.Message.Should().Contain("OutletChannel").And.NotContain("Property<Boolean>");
    }

    [Fact]
    public void A_device_of_another_type_and_an_unknown_one_are_judged_as_for_a_property_site()
    {
        Codes("OutletChannel", "outlet.channels[1].isOn", WorkflowValidationPhase.Save, DeviceType.Switch).Should().Equal("property.key-not-in-catalogue");
        Codes("OutletChannel", "outlet.channels[1].isOn", WorkflowValidationPhase.Publish, DeviceType.Unknown).Should().Equal("device.type-unknown");
        Codes("OutletChannel", "outlet.channels[1].isOn", WorkflowValidationPhase.Admission, DeviceType.Unknown).Should().BeEmpty();
    }

    [Fact]
    public void A_property_site_without_a_channel_still_takes_any_boolean_key()
    {
        PropertyTargetCheck.Judge(new PropertyRef(Device, "switch.channels[1].isOn"), Term("Boolean"), WorkflowValidationPhase.Save, DeviceType.Switch)
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("OutletChannel", "Boolean")]
    [InlineData("SwitchChannel?", "Boolean")]
    public void The_argument_readers_the_binding_scans_use_read_a_channel_atom_as_a_boolean_property(string term, string argument)
    {
        PropertyTargets.TryReadArgument(term, out var read).Should().BeTrue();

        read.Should().Be(argument);
        PropertyTargets.TryReadArgument(Term(term.TrimEnd('?')), out var parsed).Should().BeTrue();
        parsed!.ToString().Should().Be(argument);
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("LightDevice")]
    [InlineData("OutletChannels")]
    [InlineData("Collection<OutletChannel>")]
    public void The_argument_readers_read_no_other_atom_as_a_property(string term)
    {
        PropertyTargets.TryReadArgument(term, out _).Should().BeFalse();
    }
}
