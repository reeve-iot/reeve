using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.PluginAuthoring.Tests.Building;

public sealed class TokenSetAuthoringTests
{
    private static readonly string[] Rooms = { "Kuchnia", "Salon", "Przedpokój" };

    [Fact]
    public void TokenSet_carries_the_device_supplied_options_verbatim()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", controllable: true, Rooms)
            .Build();

        var areas = descriptor.Capabilities.Single(c => c.Key == "vacuum.selectedAreas");
        areas.Kind.Should().Be(CapabilityKind.TokenSet);
        areas.AllowedTokens.Should().Equal(Rooms, "room names come off the device — no canonical vocabulary exists");
    }

    [Fact]
    public void A_repeated_option_is_offered_once()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", controllable: true, new[] { "Sypialnia", "Kuchnia", "Sypialnia" })
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "vacuum.selectedAreas")
            .AllowedTokens.Should().Equal("Sypialnia", "Kuchnia");
    }

    [Fact]
    public void A_nameless_option_is_dropped_rather_than_taking_the_whole_device_down()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", controllable: true, new string?[] { "Kuchnia", null, "   ", "" }!)
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "vacuum.selectedAreas")
            .AllowedTokens.Should().Equal("Kuchnia");
    }

    [Fact]
    public void An_OpenEnum_drops_a_nameless_option_the_same_way()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Vacuum)
            .OpenEnum("vacuum.fanSpeed", controllable: true, new string?[] { "quiet", null, " " }!)
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "vacuum.fanSpeed")
            .AllowedTokens.Should().Equal("quiet");
    }

    [Fact]
    public void An_option_list_with_no_usable_name_offers_nothing_rather_than_an_empty_chip()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Vacuum)
            .OpenEnum("vacuum.fanSpeed", controllable: true, new string?[] { null, "" }!)
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "vacuum.fanSpeed").AllowedTokens.Should().BeNull();
    }

    [Fact]
    public void A_MISSING_option_list_offers_nothing_rather_than_costing_the_whole_device()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", controllable: true, options: null)
            .OpenEnum("vacuum.fanSpeed", controllable: true, options: null)
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "vacuum.selectedAreas").AllowedTokens.Should().BeNull();
        descriptor.Capabilities.Single(c => c.Key == "vacuum.fanSpeed").AllowedTokens.Should().BeNull();
    }

    [Fact]
    public void A_command_round_trips_the_whole_set_not_just_its_first_token()
    {
        var command = new DeviceCommand(
            DeviceType.Vacuum,
            new[] { DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Kuchnia", "Przedpokój" }) });

        new DeviceCommandReader(command).GetTokenSet("vacuum.selectedAreas")
            .Should().Equal("Kuchnia", "Przedpokój");
    }

    [Fact]
    public void An_empty_command_set_reads_back_as_empty_because_that_is_the_whole_home()
    {
        var command = new DeviceCommand(
            DeviceType.Vacuum,
            new[] { DeviceCommandValue.TokenSet("vacuum.selectedAreas", Array.Empty<string>()) });

        new DeviceCommandReader(command).GetTokenSet("vacuum.selectedAreas").Should().BeEmpty();
    }
}
