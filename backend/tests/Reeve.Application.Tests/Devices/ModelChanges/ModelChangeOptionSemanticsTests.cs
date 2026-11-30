using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class ModelChangeOptionSemanticsTests
{
    [Fact]
    public void Descriptor_delta_kinds_deserialize_stored_numeric_values()
    {
        var stored = new (string Json, DescriptorDeltaKind Kind)[]
        {
            ("{\"kind\":0,\"category\":0}", DescriptorDeltaKind.ChannelAdded),
            ("{\"kind\":1,\"category\":0}", DescriptorDeltaKind.ChannelRemoved),
            ("{\"kind\":2,\"category\":0}", DescriptorDeltaKind.ChannelRenumbered),
            ("{\"kind\":3,\"category\":0}", DescriptorDeltaKind.ChannelIdentityChanged),
            ("{\"kind\":4,\"category\":0}", DescriptorDeltaKind.ChannelLabelChanged),
            ("{\"kind\":5,\"category\":0}", DescriptorDeltaKind.ChannelControllabilityChanged),
            ("{\"kind\":6,\"category\":0}", DescriptorDeltaKind.CapabilityAdded),
            ("{\"kind\":7,\"category\":0}", DescriptorDeltaKind.CapabilityRemoved),
            ("{\"kind\":8,\"category\":0}", DescriptorDeltaKind.CapabilityKindChanged),
            ("{\"kind\":9,\"category\":0}", DescriptorDeltaKind.CapabilityControllabilityChanged),
            ("{\"kind\":10,\"category\":0}", DescriptorDeltaKind.CapabilityLabelChanged),
            ("{\"kind\":11,\"category\":0}", DescriptorDeltaKind.ValueDomainChanged),
            ("{\"kind\":12,\"category\":0}", DescriptorDeltaKind.OptionMetadataChanged),
            ("{\"kind\":13,\"category\":0}", DescriptorDeltaKind.CriticalityChanged),
            ("{\"kind\":14,\"category\":0}", DescriptorDeltaKind.DeviceTypeChanged),
            ("{\"kind\":15,\"category\":0}", DescriptorDeltaKind.DeviceTypeAssigned),
            ("{\"kind\":16,\"category\":0}", DescriptorDeltaKind.OptionAdded),
            ("{\"kind\":17,\"category\":0}", DescriptorDeltaKind.OptionRemoved),
            ("{\"kind\":18,\"category\":0}", DescriptorDeltaKind.AllowedTokensCleared),
            ("{\"kind\":19,\"category\":0}", DescriptorDeltaKind.AllowedTokensRestricted),
        };

        foreach (var (json, expectedKind) in stored)
        {
            var delta = System.Text.Json.JsonSerializer.Deserialize<DescriptorDelta>(json, CapabilityDescriptorSerialization.Options);
            delta!.Kind.Should().Be(expectedKind);
        }
    }

    private static CapabilityAvailability Channels(params ChannelDeclaration[] channels) =>
        new("switch.channels", CapabilityKind.Channel, true, "Channels") { Channels = channels };

    private static CapabilityAvailabilityDescriptor D(DeviceType type, params CapabilityAvailability[] capabilities) =>
        new(type, capabilities);

    private static CapabilityAvailability Mode(IReadOnlyList<string>? semantics, string? sourceId = "src-a") =>
        new("switch.mode", CapabilityKind.Enum, true, "Mode", ["a"]) { Options = [new CapabilityOption("a", sourceId, semantics)] };

    private static CapabilityAvailability Number(double min) =>
        new("switch.x", CapabilityKind.Number, false, "X", Min: min);

    [Fact]
    public void Unchanged_option_semantics_produce_no_options_delta()
    {
        var diff = DescriptorDiff.Compute(D(DeviceType.Switch, Mode(["s1"]), Number(0)),
            D(DeviceType.Switch, Mode(["s1"]), Number(1)), DeviceType.Switch);
        diff.Deltas.Should().NotContain(x => x.Kind == DescriptorDeltaKind.OptionMetadataChanged);
        diff.Classification.Should().Be(DescriptorChangeClassification.Breaking);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).ChangedKeys
            .Should().BeEquivalentTo(["switch.x"]);
    }

    [Fact]
    public void Unchanged_option_without_semantics_produces_no_options_delta()
    {
        var diff = DescriptorDiff.Compute(D(DeviceType.Switch, Mode(null), Number(0)),
            D(DeviceType.Switch, Mode(null), Number(1)), DeviceType.Switch);
        diff.Deltas.Should().NotContain(x => x.Kind == DescriptorDeltaKind.OptionMetadataChanged);
    }

    [Theory]
    [InlineData(new[] { "s1", "s2" }, new[] { "s2", "s1" }, false)]
    [InlineData(new[] { "s1" }, new[] { "s1", "s1" }, false)]
    [InlineData(new string[0], null, false)]
    [InlineData(new[] { "s1" }, new[] { "s2" }, true)]
    [InlineData(new[] { "s1" }, new string[0], true)]
    public void Option_semantics_compare_as_a_set_in_the_diff_and_the_hash_alike(string[] before, string[]? after, bool changed)
    {
        var left = D(DeviceType.Switch, Mode(before));
        var right = D(DeviceType.Switch, Mode(after));
        var diff = DescriptorDiff.Compute(left, right, DeviceType.Switch);
        (diff.Deltas.Any(x => x.Kind == DescriptorDeltaKind.OptionMetadataChanged)).Should().Be(changed);
        CanonicalDescriptor.Equals(left, right).Should().Be(!changed);
        diff.CanonicallyEqual.Should().Be(!changed);
    }

    [Fact]
    public void Option_source_id_change_is_an_options_delta_and_breaks_equality()
    {
        var left = D(DeviceType.Switch, Mode(["s1"], "src-a"));
        var right = D(DeviceType.Switch, Mode(["s1"], "src-b"));
        DescriptorDiff.Compute(left, right, DeviceType.Switch).Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.OptionMetadataChanged);
        CanonicalDescriptor.Equals(left, right).Should().BeFalse();
    }

    [Fact]
    public void Token_swap_reports_the_removed_token_as_breaking_only()
    {
        var before = new CapabilityAvailability("switch.mode", CapabilityKind.Enum, true, "Mode", ["a", "b"]);
        var after = new CapabilityAvailability("switch.mode", CapabilityKind.Enum, true, "Mode", ["a", "c"]);
        var diff = DescriptorDiff.Compute(D(DeviceType.Switch, before), D(DeviceType.Switch, after), DeviceType.Switch);

        diff.Deltas.Should().Contain(x => x.Kind == DescriptorDeltaKind.OptionRemoved
            && x.Category == DescriptorDeltaCategory.Breaking);
        diff.Deltas.Select(x => x.Kind).Should().NotContain(
            [DescriptorDeltaKind.OptionAdded, DescriptorDeltaKind.OptionMetadataChanged]);
        diff.Classification.Should().Be(DescriptorChangeClassification.Breaking);
    }

    [Fact]
    public void stored_identified_channel_whose_number_another_id_moved_onto_is_removed()
    {
        var stored = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "s", "A"), new ChannelDeclaration(2, "t", "B")));
        var incoming = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "t", "B")));
        var match = ChannelMatcher.Match(stored, incoming);
        match.Renumbered.Should().BeEquivalentTo(new Dictionary<int, int?> { [2] = 1 });
        match.Pairings["switch.channels"].Should().BeEquivalentTo(new Dictionary<int, int> { [2] = 1 });
        var diff = DescriptorDiff.Compute(stored, incoming, DeviceType.Switch);
        diff.Deltas.Should().HaveCount(2);
        diff.Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.ChannelRenumbered && x.OldNumber == 2 && x.NewNumber == 1);
        diff.Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.ChannelRemoved && x.OldNumber == 1);
    }

    [Theory]
    [InlineData(DeviceType.Light, DeviceType.Switch)]
    [InlineData(DeviceType.Switch, DeviceType.Switch)]
    public void type_change_with_id_adoption_is_structural_not_persist_only(DeviceType stored, DeviceType logical)
    {
        var diff = DescriptorDiff.Compute(D(stored, Channels(new ChannelDeclaration(1, null, "A"))),
            D(DeviceType.Light, Channels(new ChannelDeclaration(1, "x", "A"))), logical);
        diff.Deltas.Select(x => x.Kind).Should().ContainSingle().Which.Should().BeOneOf(DescriptorDeltaKind.DeviceTypeChanged, DescriptorDeltaKind.DeviceTypeAssigned);
        ModelChangePath.Decide(ModelChangeOrigin.Discovery, false, diff).Kind.Should().Be(ModelChangePathKind.Structural);
    }

    [Fact]
    public void Type_assigned_with_id_adoption_on_equal_type_is_structural_not_persist_only()
    {
        var diff = DescriptorDiff.Compute(D(DeviceType.Switch, Channels(new ChannelDeclaration(1, null, "A"))),
            D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "x", "A"))), DeviceType.Unknown);
        diff.HasAdoptedIds.Should().BeTrue();
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind.Should().Be(ModelChangePathKind.Structural);
    }

    [Theory]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged)]
    [InlineData(ModelChangeOrigin.Discovery)]
    public void type_change_with_equal_descriptors_is_structural(ModelChangeOrigin origin)
    {
        var diff = DescriptorDiff.Compute(D(DeviceType.Light, Number(0)), D(DeviceType.Light, Number(0)), DeviceType.Switch);
        diff.CanonicallyEqual.Should().BeTrue();
        ModelChangePath.Decide(origin, false, diff).Kind.Should().Be(ModelChangePathKind.Structural);
    }

    [Fact]
    public void Stored_duplicate_ids_read_as_null()
    {
        var stored = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "d", "A"), new ChannelDeclaration(2, "d", "B")));
        var incoming = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, null, "A"), new ChannelDeclaration(2, null, "B")));
        var match = ChannelMatcher.Match(stored, incoming);
        match.Descriptor.Capabilities[0].Channels!.Select(x => x.SourceId).Should().NotBeEmpty().And.OnlyContain(x => x == null);
        var diff = DescriptorDiff.Compute(stored, incoming, DeviceType.Switch);
        diff.CanonicallyEqual.Should().BeTrue();
        diff.Deltas.Should().BeEmpty();
    }

    [Fact]
    public void Stored_duplicate_number_pairs_with_nothing_by_number()
    {
        var stored = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, null, "A"), new ChannelDeclaration(1, null, "B")));
        var incoming = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "x", "A")));
        var match = ChannelMatcher.Match(stored, incoming);
        match.HasAdoptedIds.Should().BeFalse();
        match.Renumbered.Should().BeEmpty();
        match.Pairings["switch.channels"].Should().BeEmpty();
        DescriptorDiff.Compute(stored, incoming, DeviceType.Switch).Deltas.Should().Contain(x => x.Kind == DescriptorDeltaKind.ChannelAdded && x.NewNumber == 1);
    }

    [Fact]
    public void Stored_duplicate_number_does_not_pair_even_after_identity_claimed_the_other()
    {
        var stored = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "a", "A"), new ChannelDeclaration(1, null, "B")));
        var incoming = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, "x", "Z"), new ChannelDeclaration(2, "a", "A")));
        var match = ChannelMatcher.Match(stored, incoming);
        match.HasAdoptedIds.Should().BeFalse();
        match.Descriptor.Capabilities[0].Channels!.Single(x => x.Number == 1).SourceId.Should().Be("x");
        match.Renumbered.Should().BeEmpty();
        match.Pairings["switch.channels"].Should().BeEmpty();
        DescriptorDiff.Compute(stored, incoming, DeviceType.Switch).Deltas.Should().NotContain(x => x.Kind == DescriptorDeltaKind.ChannelRenumbered);
    }

    [Fact]
    public void Allowed_tokens_null_to_list_is_breaking_and_list_to_null_is_additive()
    {
        var withNull = new CapabilityAvailability("switch.e", CapabilityKind.Enum, true, "E");
        var withList = new CapabilityAvailability("switch.e", CapabilityKind.Enum, true, "E", ["a"]);
        DescriptorDiff.Compute(D(DeviceType.Switch, withNull), D(DeviceType.Switch, withList), DeviceType.Switch).Deltas
            .Should().ContainSingle().Which.Category.Should().Be(DescriptorDeltaCategory.Breaking);
        DescriptorDiff.Compute(D(DeviceType.Switch, withList), D(DeviceType.Switch, withNull), DeviceType.Switch).Deltas
            .Should().ContainSingle().Which.Category.Should().Be(DescriptorDeltaCategory.Additive);
    }

    [Fact]
    public void Stored_empty_channels_with_labels_reads_as_labels()
    {
        var stored = D(DeviceType.Switch, new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            { Channels = [], ChannelLabels = [new(1, "A")] });
        var incoming = D(DeviceType.Switch, Channels(new ChannelDeclaration(1, null, "A")));
        var diff = DescriptorDiff.Compute(stored, incoming, DeviceType.Switch);
        diff.Deltas.Should().BeEmpty();
        diff.CanonicallyEqual.Should().BeTrue();
    }

    [Theory]
    [InlineData(DeviceType.Switch, DeviceType.Unknown, DeviceType.Switch, null, DeviceType.Switch, true, ModelChangePathKind.Unchanged)]
    [InlineData(DeviceType.Unknown, DeviceType.Unknown, DeviceType.Light, null, DeviceType.Unknown, true, ModelChangePathKind.Unchanged)]
    [InlineData(DeviceType.Switch, DeviceType.Unknown, DeviceType.Unknown, null, DeviceType.Switch, true, ModelChangePathKind.Unchanged)]
    [InlineData(DeviceType.Light, DeviceType.Switch, DeviceType.Light, DescriptorDeltaKind.DeviceTypeChanged, DeviceType.Switch, false, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Switch, DeviceType.Switch, DeviceType.Light, DescriptorDeltaKind.DeviceTypeChanged, DeviceType.Switch, true, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Unknown, DeviceType.Switch, DeviceType.Light, DescriptorDeltaKind.DeviceTypeChanged, DeviceType.Switch, false, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Unknown, DeviceType.Switch, DeviceType.Unknown, DescriptorDeltaKind.DeviceTypeAssigned, DeviceType.Switch, false, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Switch, DeviceType.Switch, DeviceType.Unknown, DescriptorDeltaKind.DeviceTypeAssigned, DeviceType.Switch, true, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Light, DeviceType.Switch, DeviceType.Unknown, DescriptorDeltaKind.DeviceTypeAssigned, DeviceType.Switch, false, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Unknown, DeviceType.Switch, DeviceType.Switch, DescriptorDeltaKind.DeviceTypeAssigned, DeviceType.Switch, false, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Light, DeviceType.Switch, DeviceType.Switch, DescriptorDeltaKind.DeviceTypeAssigned, DeviceType.Switch, false, ModelChangePathKind.Structural)]
    [InlineData(DeviceType.Switch, DeviceType.Switch, DeviceType.Switch, null, DeviceType.Switch, true, ModelChangePathKind.Unchanged)]
    public void Type_table_rows_derive_delta_merged_type_equality_and_path(DeviceType stored, DeviceType reported,
        DeviceType logical, DescriptorDeltaKind? expectedDelta, DeviceType merged, bool equal, ModelChangePathKind path)
    {
        var before = D(stored, Number(0));
        var after = D(reported, Number(0));
        ChannelMatcher.Match(before, after).Descriptor.DeviceType.Should().Be(merged);
        var diff = DescriptorDiff.Compute(before, after, logical);
        diff.Deltas.Select(x => x.Kind).Should().BeEquivalentTo(expectedDelta is null ? [] : new[] { expectedDelta.Value });
        diff.CanonicallyEqual.Should().Be(equal);
        foreach (var origin in new[] { ModelChangeOrigin.Discovery, ModelChangeOrigin.Rediscover, ModelChangeOrigin.CapabilitiesChanged })
            ModelChangePath.Decide(origin, false, diff).Kind.Should().Be(path);
    }

    [Fact]
    public void assigned_delta_is_additive_and_carries_the_scan_of_a_structural_path()
    {
        var diff = DescriptorDiff.Compute(D(DeviceType.Unknown, Number(0)), D(DeviceType.Switch, Number(0)), DeviceType.Switch);
        diff.Deltas.Should().ContainSingle().Which.Category.Should().Be(DescriptorDeltaCategory.Additive);
        diff.Classification.Should().Be(DescriptorChangeClassification.Additive);
    }

    [Fact]
    public void the_persisted_descriptor_keeps_the_stored_type_and_a_second_report_is_unchanged()
    {
        var stored = D(DeviceType.Switch, Number(0));
        var persisted = ChannelMatcher.Match(stored, D(DeviceType.Unknown, Number(0))).Descriptor;
        persisted.DeviceType.Should().Be(DeviceType.Switch);
        var next = DescriptorDiff.Compute(persisted, D(DeviceType.Switch, Number(0)), DeviceType.Switch);
        next.Deltas.Should().BeEmpty();
        next.CanonicallyEqual.Should().BeTrue();
    }

    [Theory]
    [InlineData(1, ModelChangeOrigin.Startup, ModelChangePathKind.Unchanged)]
    [InlineData(1, ModelChangeOrigin.Failover, ModelChangePathKind.Unchanged)]
    [InlineData(1, ModelChangeOrigin.Collapse, ModelChangePathKind.Unchanged)]
    [InlineData(1, ModelChangeOrigin.MigrationOrObjectEdit, ModelChangePathKind.Unchanged)]
    [InlineData(1, ModelChangeOrigin.LastSourceRemoved, ModelChangePathKind.Unchanged)]
    [InlineData(2, ModelChangeOrigin.SourceAttached, ModelChangePathKind.Unchanged)]
    [InlineData(3, ModelChangeOrigin.SourceAttached, ModelChangePathKind.Structural)]
    [InlineData(4, ModelChangeOrigin.SourceRemoved, ModelChangePathKind.Structural)]
    [InlineData(5, ModelChangeOrigin.Discovery, ModelChangePathKind.Structural)]
    [InlineData(5, ModelChangeOrigin.Rediscover, ModelChangePathKind.Structural)]
    [InlineData(5, ModelChangeOrigin.CapabilitiesChanged, ModelChangePathKind.Structural)]
    [InlineData(6, ModelChangeOrigin.Discovery, ModelChangePathKind.Structural)]
    [InlineData(6, ModelChangeOrigin.Rediscover, ModelChangePathKind.Structural)]
    [InlineData(6, ModelChangeOrigin.CapabilitiesChanged, ModelChangePathKind.Structural)]
    [InlineData(7, ModelChangeOrigin.Discovery, ModelChangePathKind.Unchanged)]
    [InlineData(7, ModelChangeOrigin.Rediscover, ModelChangePathKind.Unchanged)]
    [InlineData(7, ModelChangeOrigin.CapabilitiesChanged, ModelChangePathKind.Unchanged)]
    [InlineData(8, ModelChangeOrigin.Discovery, ModelChangePathKind.PersistOnly)]
    [InlineData(8, ModelChangeOrigin.Rediscover, ModelChangePathKind.PersistOnly)]
    [InlineData(8, ModelChangeOrigin.CapabilitiesChanged, ModelChangePathKind.PersistOnly)]
    [InlineData(9, ModelChangeOrigin.Discovery, ModelChangePathKind.Structural)]
    [InlineData(9, ModelChangeOrigin.Rediscover, ModelChangePathKind.Structural)]
    [InlineData(10, ModelChangeOrigin.CapabilitiesChanged, ModelChangePathKind.Structural)]
    [InlineData(11, ModelChangeOrigin.CapabilitiesChanged, ModelChangePathKind.Passthrough)]
    public void Path_table_rows_decide_by_origin_and_delta(int row, ModelChangeOrigin origin, ModelChangePathKind expected)
    {
        var channel = (int? number, string? id) => D(DeviceType.Switch, Channels(new ChannelDeclaration(number!.Value, id, "A")), Number(0));
        var (before, after, logical) = row switch
        {
            1 or 2 or 3 or 4 or 7 => (D(DeviceType.Switch, Number(0)), D(DeviceType.Switch, Number(0)), DeviceType.Switch),
            5 => (D(DeviceType.Light, Number(0)), D(DeviceType.Light, Number(0)), DeviceType.Switch),
            6 => (null, D(DeviceType.Switch, Number(0)), DeviceType.Switch),
            8 => (channel(1, null), channel(1, "x"), DeviceType.Switch),
            9 => (D(DeviceType.Switch, Number(0)), D(DeviceType.Switch, Number(1)), DeviceType.Switch),
            10 => (D(DeviceType.Switch, Number(0)), D(DeviceType.Switch, new CapabilityAvailability("switch.x", CapabilityKind.Toggle, false, "X")), DeviceType.Switch),
            _ => (D(DeviceType.Switch, Number(0)), D(DeviceType.Switch, Number(1)), DeviceType.Switch)
        };
        if (row == 2) before = null;
        var diff = DescriptorDiff.Compute(before, after, logical);
        var result = ModelChangePath.Decide(origin, before is null, diff);
        result.Kind.Should().Be(expected);
        if (expected == ModelChangePathKind.Passthrough) result.ChangedKeys.Should().BeEquivalentTo(["switch.x"]);
        if (expected is ModelChangePathKind.Unchanged or ModelChangePathKind.PersistOnly) result.ChangedKeys.Should().BeEmpty();
    }
}
