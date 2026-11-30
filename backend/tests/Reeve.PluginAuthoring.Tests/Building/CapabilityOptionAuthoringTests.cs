using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;

namespace Reeve.PluginAuthoring.Tests.Building;

public sealed class CapabilityOptionAuthoringTests
{
    private static readonly string[] Rooms = { "Kuchnia", "Salon" };
    private static readonly string[] Modes = { "Vacuum", "Mop" };

    private static (CapabilityAvailability Capability, IReadOnlyList<string> Drops) Rooms_(params CapabilityOption[] options)
    {
        var builder = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", controllable: true, Rooms, options);
        return (builder.Build().Capabilities.Single(), builder.DroppedOptionMetadata);
    }

    private static (CapabilityAvailability Capability, IReadOnlyList<string> Drops) Modes_(params CapabilityOption[] options)
    {
        var builder = CanonicalAvailability.For(DeviceType.Vacuum)
            .OpenEnum("vacuum.fanSpeed", controllable: true, Modes, options);
        return (builder.Build().Capabilities.Single(), builder.DroppedOptionMetadata);
    }

    [Fact]
    public void Valid_metadata_rides_along_verbatim()
    {
        var (modes, drops) = Modes_(new("Vacuum", "1", ["vacuum"]), new("Mop", "7", ["mop", "quiet"]));

        modes.Options.Should().BeEquivalentTo(
            new[] { new CapabilityOption("Vacuum", "1", ["vacuum"]), new CapabilityOption("Mop", "7", ["mop", "quiet"]) },
            o => o.WithStrictOrdering());
        drops.Should().BeEmpty();
    }

    [Fact]
    public void An_option_naming_no_offered_token_is_dropped()
    {
        var (rooms, drops) = Rooms_(new("Kuchnia", "1"), new("Strych", "9"));

        rooms.Options!.Select(o => o.Token).Should().Equal("Kuchnia");
        drops.Should().ContainSingle().Which.Should().Contain("vacuum.selectedAreas").And.Contain("Strych");
    }

    [Fact]
    public void A_nameless_token_dropped_by_the_builder_takes_its_metadata_with_it()
    {
        var builder = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", true, new[] { "Kuchnia", " " }, new CapabilityOption[] { new("Kuchnia", "1"), new(" ", "2") });

        builder.Build().Capabilities.Single().Options!.Select(o => o.Token).Should().Equal("Kuchnia");
        builder.DroppedOptionMetadata.Should().BeEmpty("a Matter area without a name would otherwise warn on every discovery");
    }

    [Fact]
    public void A_repeated_option_keeps_only_its_first_mention()
    {
        var (rooms, drops) = Rooms_(new("Kuchnia", "1"), new("Kuchnia", "5"));

        rooms.Options.Should().ContainSingle().Which.SourceId.Should().Be("1");
        drops.Should().ContainSingle();
    }

    [Fact]
    public void A_duplicated_source_id_costs_every_source_id_but_keeps_the_meaning()
    {
        var (modes, drops) = Modes_(new("Vacuum", "1", ["vacuum"]), new("Mop", "1", ["mop"]));

        modes.Options!.Select(o => o.SourceId).Should().NotBeEmpty().And.AllSatisfy(id => id.Should().BeNull());
        modes.Options!.Select(o => o.Semantics![0]).Should().Equal("vacuum", "mop");
        drops.Should().ContainSingle().Which.Should().Contain("repeated");
    }

    [Fact]
    public void A_blank_source_id_reads_as_none()
    {
        var (rooms, drops) = Rooms_(new("Kuchnia", " "), new("Salon", "2"));

        rooms.Options!.Select(o => o.Token).Should().Equal("Salon");
        drops.Should().ContainSingle();
    }

    [Fact]
    public void A_semantic_token_outside_the_vocabulary_is_dropped_and_the_rest_kept()
    {
        var (modes, drops) = Modes_(new CapabilityOption("Vacuum", null, ["vacuum", "turbo"]));

        modes.Options!.Single().Semantics.Should().Equal("vacuum");
        drops.Should().ContainSingle().Which.Should().Contain("turbo");
    }

    [Fact]
    public void A_capability_with_no_vocabulary_accepts_no_semantics_but_keeps_source_ids()
    {
        var (rooms, drops) = Rooms_(new CapabilityOption("Kuchnia", "1", ["vacuum"]));

        rooms.Options!.Single().Should().Be(new CapabilityOption("Kuchnia", "1"));
        drops.Should().ContainSingle();
    }

    [Fact]
    public void When_nothing_survives_the_capability_carries_no_options_at_all()
    {
        var (rooms, _) = Rooms_(new CapabilityOption("Strych", "9"));

        rooms.Options.Should().BeNull();
        rooms.AllowedTokens.Should().Equal(Rooms, "losing metadata never costs the capability");
    }

    [Fact]
    public void The_existing_overloads_carry_no_options_and_report_no_drops()
    {
        var builder = CanonicalAvailability.For(DeviceType.Vacuum)
            .TokenSet("vacuum.selectedAreas", true, Rooms)
            .OpenEnum("vacuum.fanSpeed", true, Modes);

        builder.Build().Capabilities.Should().NotBeEmpty().And.AllSatisfy(c => c.Options.Should().BeNull());
        builder.DroppedOptionMetadata.Should().BeEmpty();
    }

    [Fact]
    public void A_repeated_tokens_source_id_never_counts_toward_a_duplicate()
    {
        var (rooms, _) = Rooms_(new("Kuchnia", "1"), new("Kuchnia", "2"), new("Salon", "2"));

        rooms.Options.Should().BeEquivalentTo(
            new[] { new CapabilityOption("Kuchnia", "1"), new CapabilityOption("Salon", "2") },
            o => o.WithStrictOrdering());
    }

    [Fact]
    public void Reasons_for_one_capability_collapse_into_a_single_entry()
    {
        var (_, drops) = Modes_(new("Strych", "9"), new("Vacuum", " ", ["turbo"]));

        drops.Should().ContainSingle().Which.Should().Contain("Strych").And.Contain("blank").And.Contain("turbo");
    }

    [Fact]
    public void A_blank_source_id_is_cleared_not_the_option()
    {
        var (modes, _) = Modes_(new CapabilityOption("Vacuum", " ", ["vacuum"]));

        var option = modes.Options!.Single();
        option.SourceId.Should().BeNull();
        option.Semantics.Should().Equal("vacuum");
    }

    [Fact]
    public void Null_inputs_are_dropped_or_cleaned_without_throwing()
    {
        var builder = CanonicalAvailability.For(DeviceType.Vacuum)
            .OpenEnum("vacuum.fanSpeed", true, Modes, new List<CapabilityOption>
            {
                null!,
                new(null!, "1"),
                new("Vacuum", "2", new List<string> { null!, "vacuum" }),
            });

        var capability = builder.Build().Capabilities.Single();
        capability.Options!.Single().Should().BeEquivalentTo(new CapabilityOption("Vacuum", "2", ["vacuum"]));
        builder.DroppedOptionMetadata.Should().ContainSingle().Which.Should().Contain("a null option");
    }
}
