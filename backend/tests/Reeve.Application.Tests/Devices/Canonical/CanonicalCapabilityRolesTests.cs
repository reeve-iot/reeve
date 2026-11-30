using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalCapabilityRolesTests
{
    private static readonly CanonicalCapabilityDescriptor[] Catalogue =
        CanonicalCapabilityCatalog.All.Values.SelectMany(list => list).ToArray();

    [Fact]
    public void A_declared_role_wins_whether_or_not_the_instance_is_controllable()
    {
        var declared = Catalogue.Where(d => d.Role is not null).ToArray();
        declared.Should().NotBeEmpty();

        foreach (var descriptor in declared)
        {
            CanonicalCapabilityRoles.Resolve(descriptor.Key, controllable: true).Should().Be(descriptor.Role!.Value, descriptor.Key);
            CanonicalCapabilityRoles.Resolve(descriptor.Key, controllable: false).Should().Be(descriptor.Role!.Value, descriptor.Key);
        }
    }

    [Fact]
    public void An_undeclared_key_is_a_control_when_commandable_and_a_reading_when_not()
    {
        var undeclared = Catalogue.First(d => d.Role is null && d.Kind == CapabilityKind.Number);

        CanonicalCapabilityRoles.Resolve(undeclared.Key, controllable: true).Should().Be(CapabilityRole.Control);
        CanonicalCapabilityRoles.Resolve(undeclared.Key, controllable: false).Should().Be(CapabilityRole.Reading);
    }

    [Fact]
    public void A_key_the_catalogue_does_not_know_is_tiered_by_controllability()
    {
        CanonicalCapabilityRoles.Resolve("vendor.unlisted", controllable: true).Should().Be(CapabilityRole.Control);
        CanonicalCapabilityRoles.Resolve("vendor.unlisted", controllable: false).Should().Be(CapabilityRole.Reading);
    }

    [Fact]
    public void A_raw_property_the_catalogue_does_not_declare_gets_no_role_while_a_catalogue_key_does()
    {
        CanonicalCapabilityRoles.ResolveCanonical("linkquality", controllable: false).Should().BeNull();
        CanonicalCapabilityRoles.ResolveCanonical("vendor.unlisted", controllable: true).Should().BeNull();

        var known = Catalogue.First(d => d.Kind == CapabilityKind.Number);
        CanonicalCapabilityRoles.ResolveCanonical(known.Key, controllable: true)
            .Should().Be(CanonicalCapabilityRoles.Resolve(known.Key, controllable: true));
    }

    [Fact]
    public void A_channel_member_and_a_declared_channel_list_are_channel_state_but_a_measurement_is_not()
    {
        var channelList = Catalogue.First(d => d.Kind == CapabilityKind.Channel);
        var measurement = Catalogue.First(d => d.Kind == CapabilityKind.Number);

        CanonicalCapabilityRoles.IsChannelState("switch.channels[2].isOn").Should().BeTrue();
        CanonicalCapabilityRoles.IsChannelState(channelList.Key).Should().BeTrue();
        CanonicalCapabilityRoles.IsChannelState(measurement.Key).Should().BeFalse();
    }
}
