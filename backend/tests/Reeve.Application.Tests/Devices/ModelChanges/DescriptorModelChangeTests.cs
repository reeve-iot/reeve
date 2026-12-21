using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class DescriptorModelChangeTests
{
    private static CapabilityAvailability C(string key, CapabilityKind kind = CapabilityKind.Toggle,
        bool controllable = false, string label = "Label", string? unit = null, double? min = null,
        double? max = null, double? step = null, string[]? tokens = null, bool critical = false,
        int? channel = null, string? sourceId = null, string channelLabel = "Channel", bool channelControl = true,
        string[]? optionTokens = null) =>
        new(key, kind, controllable, label, tokens, unit, min, max, step, null, critical)
        {
            Channels = channel is null ? null : [new ChannelDeclaration(channel.Value, sourceId, channelLabel, channelControl)],
            Options = optionTokens?.Select(token => new CapabilityOption(token)).ToArray()
        };

    private static CapabilityAvailabilityDescriptor D(params CapabilityAvailability[] capabilities) =>
        new(DeviceType.Switch, capabilities);

    private static CapabilityAvailability Channels(params ChannelDeclaration[] channels) =>
        new("switch.channels", CapabilityKind.Channel, true, "Channels") { Channels = channels };

    private static DescriptorDelta Delta(CapabilityAvailabilityDescriptor oldValue,
        CapabilityAvailabilityDescriptor newValue) => DescriptorDiff.Compute(oldValue, newValue, DeviceType.Switch).Deltas.Single();

    [Fact]
    public void Canonical_equality_ignores_property_and_channel_and_option_order()
    {
        var a = D(Channels(new ChannelDeclaration(2, "b", "Channel"), new ChannelDeclaration(1, "a", "Channel")),
            C("switch.mode", CapabilityKind.Enum, optionTokens: ["b", "a"], tokens: ["b", "a"]));
        var b = D(C("switch.mode", CapabilityKind.Enum, optionTokens: ["a", "b"], tokens: ["a", "b"]),
            Channels(new ChannelDeclaration(1, "a", "Channel"), new ChannelDeclaration(2, "b", "Channel")));
        CanonicalDescriptor.Equals(a, b).Should().BeTrue();
        CanonicalDescriptor.Hash(a).Should().Be(CanonicalDescriptor.Hash(b));
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, DescriptorDiff.Compute(a, b, DeviceType.Switch)).Kind
            .Should().Be(ModelChangePathKind.Unchanged);
    }

    [Fact] public void channel_added_inside_capability_is_additive_and_structural()
    {
        var before = D(Channels(new ChannelDeclaration(1, "a", "A")));
        var after = D(Channels(new ChannelDeclaration(1, "a", "A"), new ChannelDeclaration(2, "b", "B")));
        var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch);
        diff.Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.ChannelAdded && x.NewNumber == 2)
            .Which.Category.Should().Be(DescriptorDeltaCategory.Additive);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind
            .Should().Be(ModelChangePathKind.Structural);
    }
    [Fact] public void channel_removed_inside_capability_is_breaking_and_structural()
    {
        var before = D(Channels(new ChannelDeclaration(1, "a", "A"), new ChannelDeclaration(2, "b", "B")));
        var after = D(Channels(new ChannelDeclaration(1, "a", "A")));
        var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch);
        diff.Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.ChannelRemoved && x.OldNumber == 2)
            .Which.Category.Should().Be(DescriptorDeltaCategory.Breaking);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind
            .Should().Be(ModelChangePathKind.Structural);
    }
    [Fact] public void non_channel_capability_added_is_additive() =>
        Delta(D(), D(C("switch.isOn"))).Kind.Should().Be(DescriptorDeltaKind.CapabilityAdded);
    [Fact] public void channel_capability_added_is_structural() =>
        Delta(D(), D(C("switch.channels", CapabilityKind.Channel, channel: 1))).Kind.Should().Be(DescriptorDeltaKind.ChannelAdded);
    [Fact] public void non_channel_capability_removed_is_breaking() =>
        Delta(D(C("switch.isOn")), D()).Category.Should().Be(DescriptorDeltaCategory.Breaking);
    [Fact] public void channel_capability_removed_is_breaking() =>
        Delta(D(C("switch.channels", CapabilityKind.Channel, channel: 1)), D()).Kind.Should().Be(DescriptorDeltaKind.ChannelRemoved);
    [Fact] public void kind_change_is_breaking() =>
        Delta(D(C("switch.x")), D(C("switch.x", CapabilityKind.Number))).Kind.Should().Be(DescriptorDeltaKind.CapabilityKindChanged);
    [Fact] public void channel_label_change_is_additive() =>
        Delta(D(C("switch.channels", CapabilityKind.Channel, channel: 1, channelLabel: "A")), D(C("switch.channels", CapabilityKind.Channel, channel: 1, channelLabel: "B"))).Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Fact] public void channel_controllability_change_is_additive() =>
        Delta(D(C("switch.channels", CapabilityKind.Channel, channel: 1, channelControl: true)), D(C("switch.channels", CapabilityKind.Channel, channel: 1, channelControl: false))).Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Fact] public void capability_controllability_change_is_additive() =>
        Delta(D(C("switch.x", controllable: true)), D(C("switch.x", controllable: false))).Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Fact] public void capability_label_change_is_additive() =>
        Delta(D(C("switch.x", label: "A")), D(C("switch.x", label: "B"))).Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Theory] [InlineData("unit")] [InlineData("min")] [InlineData("max")] [InlineData("step")]
    public void domain_change_is_breaking(string field)
    {
        var before = C("switch.x", CapabilityKind.Number, unit: "u", min: 0, max: 10, step: 1);
        var after = field switch { "unit" => C("switch.x", CapabilityKind.Number, unit: "v", min: 0, max: 10, step: 1), "min" => C("switch.x", CapabilityKind.Number, unit: "u", min: 1, max: 10, step: 1), "max" => C("switch.x", CapabilityKind.Number, unit: "u", min: 0, max: 9, step: 1), _ => C("switch.x", CapabilityKind.Number, unit: "u", min: 0, max: 10, step: 2) };
        Delta(D(before), D(after)).Kind.Should().Be(DescriptorDeltaKind.ValueDomainChanged);
    }
    [Fact]
    public void Domain_change_and_token_growth_report_both_deltas()
    {
        var before = C("switch.x", CapabilityKind.Enum, unit: "u", tokens: ["a"]);
        var after = C("switch.x", CapabilityKind.Enum, unit: "v", tokens: ["a", "b"]);

        var deltas = DescriptorDiff.Compute(D(before), D(after), DeviceType.Switch).Deltas;

        deltas.Should().Contain(x => x.Kind == DescriptorDeltaKind.ValueDomainChanged);
        deltas.Should().Contain(x => x.Kind == DescriptorDeltaKind.OptionAdded);
    }
    [Fact] public void token_superset_is_additive() =>
        Delta(D(C("switch.x", CapabilityKind.Enum, tokens: ["a"])), D(C("switch.x", CapabilityKind.Enum, tokens: ["a", "b"]))).Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Fact] public void token_removal_is_breaking() =>
        Delta(D(C("switch.x", CapabilityKind.Enum, tokens: ["a", "b"])), D(C("switch.x", CapabilityKind.Enum, tokens: ["a"]))).Category.Should().Be(DescriptorDeltaCategory.Breaking);
    [Fact] public void source_identity_move_is_breaking_and_mapped() { var before = D(C("switch.channels", CapabilityKind.Channel, channel: 1, sourceId: "x")); var after = D(C("switch.channels", CapabilityKind.Channel, channel: 2, sourceId: "x")); var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch); diff.Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.ChannelRenumbered).Which.Category.Should().Be(DescriptorDeltaCategory.Breaking); ChannelMatcher.Match(before, after).Renumbered.Should().ContainKey(1).WhoseValue.Should().Be(2); }
    [Fact] public void changed_non_null_identity_at_same_number_is_identity_change() { var before = D(C("switch.channels", CapabilityKind.Channel, channel: 1, sourceId: "x")); var after = D(C("switch.channels", CapabilityKind.Channel, channel: 1, sourceId: "y")); var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch); diff.Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.ChannelIdentityChanged).Which.Category.Should().Be(DescriptorDeltaCategory.Breaking); diff.Classification.Should().Be(DescriptorChangeClassification.Breaking); ChannelMatcher.Match(before, after).Renumbered.Should().ContainKey(1).WhoseValue.Should().BeNull(); }
    [Fact] public void device_type_change_is_breaking() =>
        DescriptorDiff.Compute(D(), new CapabilityAvailabilityDescriptor(DeviceType.Light, []), DeviceType.Switch).Deltas.Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.DeviceTypeChanged).Which.Category.Should().Be(DescriptorDeltaCategory.Breaking);
    [Fact] public void Unknown_reported_type_is_assigned_to_unknown_logical_device_additively() =>
        DescriptorDiff.Compute(new CapabilityAvailabilityDescriptor(DeviceType.Unknown, []), new CapabilityAvailabilityDescriptor(DeviceType.Switch, []), DeviceType.Unknown).Deltas
            .Should().ContainSingle(x => x.Kind == DescriptorDeltaKind.DeviceTypeAssigned).Which.Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Fact] public void Unknown_reported_type_does_not_change_concrete_logical_device() =>
        DescriptorDiff.Compute(new CapabilityAvailabilityDescriptor(DeviceType.Switch, []), new CapabilityAvailabilityDescriptor(DeviceType.Unknown, []), DeviceType.Switch).Classification
            .Should().Be(DescriptorChangeClassification.None);
    [Fact] public void critical_flag_change_is_additive() =>
        Delta(D(C("switch.x", critical: false)), D(C("switch.x", critical: true))).Category.Should().Be(DescriptorDeltaCategory.Additive);
    [Fact] public void option_metadata_change_is_additive() =>
        Delta(D(C("switch.x", optionTokens: ["a"])), D(C("switch.x", optionTokens: ["b"]))).Category.Should().Be(DescriptorDeltaCategory.Additive);

    [Fact] public void bootstraps_null_stored_id_by_number_as_persist_only() { var oldValue = D(C("switch.channels", CapabilityKind.Channel, channel: 1)); var newValue = D(C("switch.channels", CapabilityKind.Channel, channel: 1, sourceId: "x")); var match = ChannelMatcher.Match(oldValue, newValue); match.Descriptor.Capabilities[0].Channels![0].SourceId.Should().Be("x"); match.Renumbered.Should().BeEmpty(); var diff = DescriptorDiff.Compute(oldValue, newValue, DeviceType.Switch); diff.HasAdoptedIds.Should().BeTrue(); diff.AdoptionOnly.Should().BeTrue(); CanonicalDescriptor.Equals(oldValue, newValue).Should().BeFalse(); ModelChangePath.Decide(ModelChangeOrigin.Discovery, false, diff).Kind.Should().Be(ModelChangePathKind.PersistOnly); }
    [Fact] public void preserves_stored_id_when_incoming_id_is_null() { var oldValue = D(C("switch.channels", CapabilityKind.Channel, channel: 1, sourceId: "x")); var newValue = D(C("switch.channels", CapabilityKind.Channel, channel: 1)); var match = ChannelMatcher.Match(oldValue, newValue); match.Descriptor.Capabilities[0].Channels![0].SourceId.Should().Be("x"); }
    [Fact] public void reordering_is_unchanged() => CanonicalDescriptor.Equals(D(C("switch.x"), C("switch.y")), D(C("switch.y"), C("switch.x"))).Should().BeTrue();
    [Fact] public void first_descriptor_reports_additions() => DescriptorDiff.Compute(null, D(C("switch.x")), DeviceType.Switch).Classification.Should().Be(DescriptorChangeClassification.Additive);
    [Fact] public void mixed_addition_and_removal_is_mixed() => DescriptorDiff.Compute(D(C("switch.old")), D(C("switch.new")), DeviceType.Switch).Classification.Should().Be(DescriptorChangeClassification.Mixed);

    [Fact] public void Bootstrap_accepts_both_null_ids_without_inventing_one() { var m = ChannelMatcher.Match(D(C("switch.channels", CapabilityKind.Channel, channel: 1)), D(C("switch.channels", CapabilityKind.Channel, channel: 1))); m.Descriptor.Capabilities[0].Channels![0].SourceId.Should().BeNull(); }
    [Fact] public void Match_uses_identity_first_for_move_plus_new_channel_without_duplicate_identity() { var m = ChannelMatcher.Match(D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(2, "y", "Y"))), D(Channels(new ChannelDeclaration(1, "z", "Z"), new ChannelDeclaration(2, "y", "Y"), new ChannelDeclaration(3, "x", "X")))); m.Descriptor.Capabilities.SelectMany(x => x.Channels ?? []).Select(x => x.SourceId).Where(x => x is not null).Should().OnlyHaveUniqueItems(); m.Renumbered.Should().ContainKey(1).WhoseValue.Should().Be(3); }
    [Fact] public void Duplicate_identity_or_number_is_rejected() { var act = () => ChannelMatcher.Match(D(), D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(2, "x", "Duplicate")))); act.Should().Throw<ArgumentException>(); }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)] [InlineData(11)]
    public void Pairing_table_rows_are_exclusive_and_report_their_map_delta_and_path(int row)
    {
        ChannelDeclaration Ch(int number, string? id) => new(number, id, "L");
        var (stored, report, map, deltas, path) = row switch
        {
            1 => (new[] { Ch(1, "s") }, new[] { Ch(1, "s") }, new Dictionary<int, int?>(), Array.Empty<(DescriptorDeltaKind, int?, int?)>(), ModelChangePathKind.Unchanged),
            2 => (new[] { Ch(1, "s") }, new[] { Ch(2, "s") }, new Dictionary<int, int?> { [1] = 2 },
                new[] { (DescriptorDeltaKind.ChannelRenumbered, (int?)1, (int?)2) }, ModelChangePathKind.Structural),
            3 => (new[] { Ch(3, "s") }, new[] { Ch(3, null) }, new Dictionary<int, int?>(), Array.Empty<(DescriptorDeltaKind, int?, int?)>(), ModelChangePathKind.Unchanged),
            4 => (new[] { Ch(1, "s") }, new[] { Ch(1, "i") }, new Dictionary<int, int?> { [1] = null },
                new[] { (DescriptorDeltaKind.ChannelIdentityChanged, (int?)1, (int?)1) }, ModelChangePathKind.Structural),
            5 => (new[] { Ch(1, "s"), Ch(2, "t") }, new[] { Ch(1, "t") }, new Dictionary<int, int?> { [2] = 1 },
                new[] { (DescriptorDeltaKind.ChannelRenumbered, (int?)2, (int?)1), (DescriptorDeltaKind.ChannelRemoved, (int?)1, (int?)null) },
                ModelChangePathKind.Structural),
            6 => (new[] { Ch(1, "s") }, Array.Empty<ChannelDeclaration>(), new Dictionary<int, int?>(),
                new[] { (DescriptorDeltaKind.ChannelRemoved, (int?)null, (int?)null) }, ModelChangePathKind.Structural),
            7 => (new[] { Ch(1, null) }, new[] { Ch(1, null) }, new Dictionary<int, int?>(), Array.Empty<(DescriptorDeltaKind, int?, int?)>(), ModelChangePathKind.Unchanged),
            8 => (new[] { Ch(1, null) }, new[] { Ch(1, "i") }, new Dictionary<int, int?>(), Array.Empty<(DescriptorDeltaKind, int?, int?)>(), ModelChangePathKind.PersistOnly),
            9 => (new[] { Ch(1, null), Ch(2, "s") }, new[] { Ch(1, "s") }, new Dictionary<int, int?> { [2] = 1 },
                new[] { (DescriptorDeltaKind.ChannelRenumbered, (int?)2, (int?)1), (DescriptorDeltaKind.ChannelRemoved, (int?)1, (int?)null) },
                ModelChangePathKind.Structural),
            10 => (new[] { Ch(1, null) }, Array.Empty<ChannelDeclaration>(), new Dictionary<int, int?>(),
                new[] { (DescriptorDeltaKind.ChannelRemoved, (int?)null, (int?)null) }, ModelChangePathKind.Structural),
            _ => (new[] { Ch(1, "s") }, new[] { Ch(1, "s"), Ch(2, "i") }, new Dictionary<int, int?>(),
                new[] { (DescriptorDeltaKind.ChannelAdded, (int?)null, (int?)2) }, ModelChangePathKind.Structural)
        };
        var before = D(Channels(stored));
        var after = row is 6 or 10 ? D() : D(Channels(report));
        var match = ChannelMatcher.Match(before, after);
        var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch);
        match.Renumbered.Should().BeEquivalentTo(map);
        diff.Deltas.Select(x => (x.Kind, x.OldNumber, x.NewNumber)).Should().BeEquivalentTo(deltas);
        diff.HasAdoptedIds.Should().Be(row == 8);
        ModelChangePath.Decide(ModelChangeOrigin.Discovery, false, diff).Kind.Should().Be(path);
        var pairs = match.Pairings.GetValueOrDefault("switch.channels") ?? new Dictionary<int, int>();
        switch (row)
        {
            case 1 or 3 or 7 or 8 or 11: pairs.Should().BeEquivalentTo(new Dictionary<int, int> { [stored[0].Number] = report[0].Number }); break;
            case 2 or 4: pairs.Should().BeEquivalentTo(new Dictionary<int, int> { [1] = report[0].Number }); break;
            case 5 or 9: pairs.Should().BeEquivalentTo(new Dictionary<int, int> { [2] = 1 }).And.NotContainKey(1); break;
            default: pairs.Should().BeEmpty(); break;
        }
        if (row is 3 or 8) match.Descriptor.Capabilities[0].Channels![0].SourceId.Should().Be(row == 3 ? "s" : "i");
    }

    [Theory]
    [InlineData(ModelChangeOrigin.Discovery, false, ModelChangePathKind.Structural)]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged, true, ModelChangePathKind.Structural)]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged, false, ModelChangePathKind.Passthrough)]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged, false, ModelChangePathKind.Structural)]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.Discovery, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.Startup, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.SourceAttached, false, ModelChangePathKind.Structural)]
    [InlineData(ModelChangeOrigin.SourceAttached, true, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.SourceRemoved, false, ModelChangePathKind.Structural)]
    [InlineData(ModelChangeOrigin.LastSourceRemoved, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.Rediscover, false, ModelChangePathKind.Structural)]
    [InlineData(ModelChangeOrigin.Rediscover, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.Failover, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.Collapse, false, ModelChangePathKind.Unchanged)]
    [InlineData(ModelChangeOrigin.MigrationOrObjectEdit, false, ModelChangePathKind.Unchanged)]
    public void Table_P_paths_decide(ModelChangeOrigin origin, bool storedNull, ModelChangePathKind expected)
    {
        var before = storedNull ? null : D(C("switch.x"));
        var after = expected switch
        {
            ModelChangePathKind.Passthrough => D(C("switch.x", label: "New")),
            ModelChangePathKind.Structural when origin is ModelChangeOrigin.Discovery or ModelChangeOrigin.Rediscover =>
                D(C("switch.x"), C("switch.y")),
            ModelChangePathKind.Structural when origin == ModelChangeOrigin.CapabilitiesChanged => D(C("switch.x", CapabilityKind.Number)),
            _ => before ?? D(C("switch.x"))
        };
        var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch);
        ModelChangePath.Decide(origin, storedNull, diff).Kind.Should().Be(expected);
    }

    [Theory]
    [InlineData(1, DescriptorDeltaKind.ChannelAdded, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Structural)]
    [InlineData(2, DescriptorDeltaKind.ChannelRemoved, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Structural)]
    [InlineData(3, DescriptorDeltaKind.CapabilityAdded, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    [InlineData(4, DescriptorDeltaKind.CapabilityRemoved, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Passthrough)]
    [InlineData(5, DescriptorDeltaKind.CapabilityKindChanged, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Structural)]
    [InlineData(6, DescriptorDeltaKind.ChannelLabelChanged, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    [InlineData(7, DescriptorDeltaKind.ChannelControllabilityChanged, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    [InlineData(8, DescriptorDeltaKind.CapabilityLabelChanged, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    [InlineData(9, DescriptorDeltaKind.ValueDomainChanged, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Passthrough)]
    [InlineData(10, DescriptorDeltaKind.OptionAdded, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    [InlineData(11, DescriptorDeltaKind.OptionRemoved, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Passthrough)]
    [InlineData(12, DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Structural)]
    [InlineData(13, DescriptorDeltaKind.DeviceTypeChanged, DescriptorDeltaCategory.Breaking, DescriptorChangeClassification.Breaking, ModelChangePathKind.Structural)]
    [InlineData(14, DescriptorDeltaKind.CriticalityChanged, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    [InlineData(15, DescriptorDeltaKind.OptionMetadataChanged, DescriptorDeltaCategory.Additive, DescriptorChangeClassification.Additive, ModelChangePathKind.Passthrough)]
    public void Table_D_rows_assert_delta_category_classification_and_path(int row, DescriptorDeltaKind kind,
        DescriptorDeltaCategory category, DescriptorChangeClassification classification, ModelChangePathKind path)
    {
        var (before, after, logicalType) = row switch
        {
            1 => (D(Channels(new ChannelDeclaration(1, "a", "A"))), D(Channels(new ChannelDeclaration(1, "a", "A"), new ChannelDeclaration(2, "b", "B"))), DeviceType.Switch),
            2 => (D(Channels(new ChannelDeclaration(1, "a", "A"), new ChannelDeclaration(2, "b", "B"))), D(Channels(new ChannelDeclaration(1, "a", "A"))), DeviceType.Switch),
            3 => (D(C("switch.old")), D(C("switch.old"), C("switch.new")), DeviceType.Switch),
            4 => (D(C("switch.old"), C("switch.new")), D(C("switch.old")), DeviceType.Switch),
            5 => (D(C("switch.x")), D(C("switch.x", CapabilityKind.Number)), DeviceType.Switch),
            6 => (D(Channels(new ChannelDeclaration(1, "a", "Old"))), D(Channels(new ChannelDeclaration(1, "a", "New"))), DeviceType.Switch),
            7 => (D(C("switch.channels", CapabilityKind.Channel, channel: 1, channelControl: true)), D(C("switch.channels", CapabilityKind.Channel, channel: 1, channelControl: false)), DeviceType.Switch),
            8 => (D(C("switch.x", label: "Old")), D(C("switch.x", label: "New")), DeviceType.Switch),
            9 => (D(C("switch.x", CapabilityKind.Number, min: 0, max: 10)), D(C("switch.x", CapabilityKind.Number, min: 1, max: 10)), DeviceType.Switch),
            10 => (D(C("switch.x", CapabilityKind.Enum, tokens: ["a"])), D(C("switch.x", CapabilityKind.Enum, tokens: ["a", "b"])), DeviceType.Switch),
            11 => (D(C("switch.x", CapabilityKind.Enum, tokens: ["a", "b"])), D(C("switch.x", CapabilityKind.Enum, tokens: ["a"])), DeviceType.Switch),
            12 => (D(C("switch.channels", CapabilityKind.Channel, channel: 1, sourceId: "a")), D(C("switch.channels", CapabilityKind.Channel, channel: 2, sourceId: "a")), DeviceType.Switch),
            13 => (D(), new CapabilityAvailabilityDescriptor(DeviceType.Light, []), DeviceType.Switch),
            14 => (D(C("switch.x", critical: false)), D(C("switch.x", critical: true)), DeviceType.Switch),
            _ => (D(C("switch.x", optionTokens: ["a"])), D(C("switch.x", optionTokens: ["b"])), DeviceType.Switch)
        };
        var diff = DescriptorDiff.Compute(before, after, logicalType);
        diff.Deltas.Should().Contain(x => x.Kind == kind && x.Category == category);
        diff.Classification.Should().Be(classification);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind.Should().Be(path);
    }

    [Fact]
    public void Passthrough_path_returns_only_changed_capability_keys()
    {
        var before = D(C("switch.one"), C("switch.two"));
        var after = D(C("switch.one", label: "Changed"), C("switch.two"));
        var result = ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, DescriptorDiff.Compute(before, after, DeviceType.Switch));
        result.Kind.Should().Be(ModelChangePathKind.Passthrough);
        result.ChangedKeys.Should().BeEquivalentTo(["switch.one"]);
    }

    [Fact]
    public void Identified_removed_channels_are_not_in_renumber_map()
    {
        var before = D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(2, "y", "Y")));
        var after = D(Channels(new ChannelDeclaration(2, "y", "Y")));
        ChannelMatcher.Match(before, after).Renumbered.Should().NotContainKey(1);
    }

    [Fact]
    public void Id_adoption_with_another_descriptor_change_is_not_persist_only()
    {
        var before = D(Channels(new ChannelDeclaration(1, null, "A")), C("switch.mode", label: "Old"));
        var after = D(Channels(new ChannelDeclaration(1, "x", "A")), C("switch.mode", label: "New"));
        var diff = DescriptorDiff.Compute(before, after, DeviceType.Switch);
        diff.HasAdoptedIds.Should().BeTrue();
        diff.AdoptionOnly.Should().BeFalse();
        ModelChangePath.Decide(ModelChangeOrigin.Discovery, false, diff).Kind.Should().Be(ModelChangePathKind.Structural);
    }

    [Fact]
    public void All_identified_channel_removals_are_absent_from_renumber_map()
    {
        var before = D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(2, "y", "Y")));
        var after = D();
        var map = ChannelMatcher.Match(before, after).Renumbered;
        map.Should().NotContainKey(1);
        map.Should().NotContainKey(2);
    }

    [Fact]
    public void null_id_move_plus_new_channel_keeps_ids_unique_and_is_order_independent()
    {
        var before = D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(2, "y", "Y")));
        var first = D(Channels(new ChannelDeclaration(1, null, "New"), new ChannelDeclaration(2, "y", "Y"), new ChannelDeclaration(3, "x", "X")));
        var permuted = D(Channels(new ChannelDeclaration(3, "x", "X"), new ChannelDeclaration(2, "y", "Y"), new ChannelDeclaration(1, null, "New")));
        var match = ChannelMatcher.Match(before, first);
        var second = ChannelMatcher.Match(before, permuted);
        match.Descriptor.Capabilities[0].Channels!.Select(x => x.SourceId).Where(x => x is not null).Should().OnlyHaveUniqueItems();
        match.Renumbered.Should().ContainKey(1).WhoseValue.Should().Be(3);
        CanonicalDescriptor.Hash(match.Descriptor).Should().Be(CanonicalDescriptor.Hash(second.Descriptor));
        var diff = DescriptorDiff.Compute(before, first, DeviceType.Switch);
        diff.Deltas.Should().Contain(x => x.Kind == DescriptorDeltaKind.ChannelAdded && x.NewNumber == 1);
        diff.Classification.Should().Be(DescriptorChangeClassification.Mixed);
    }

    [Fact]
    public void move_plus_new_channel_reports_added_channel_and_mixed_classification()
    {
        var diff = DescriptorDiff.Compute(D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(2, "y", "Y"))),
            D(Channels(new ChannelDeclaration(1, "z", "Z"), new ChannelDeclaration(2, "y", "Y"), new ChannelDeclaration(3, "x", "X"))), DeviceType.Switch);
        diff.Deltas.Should().Contain(x => x.Kind == DescriptorDeltaKind.ChannelAdded && x.NewNumber == 1);
        diff.Classification.Should().Be(DescriptorChangeClassification.Mixed);
    }

    [Fact]
    public void options_with_semantics_round_tripped_through_storage_are_unchanged()
    {
        var incoming = D(new CapabilityAvailability("switch.mode", CapabilityKind.Enum, true, "Mode", ["a"])
        { Options = [new CapabilityOption("a", "src-a", ["some.semantic"])] });
        var stored = System.Text.Json.JsonSerializer.Deserialize<CapabilityAvailabilityDescriptor>(
            System.Text.Json.JsonSerializer.Serialize(incoming, CapabilityDescriptorSerialization.Options),
            CapabilityDescriptorSerialization.Options);
        var diff = DescriptorDiff.Compute(stored, incoming, DeviceType.Switch);
        ModelChangePath.Decide(ModelChangeOrigin.Discovery, false, diff).Kind.Should().Be(ModelChangePathKind.Unchanged);
    }

    [Fact]
    public void channel_capability_label_change_is_structural()
    {
        var before = D(Channels(new ChannelDeclaration(1, "x", "X")));
        var after = D(Channels(new ChannelDeclaration(1, "x", "X")) with { Label = "Relays" });
        CanonicalDescriptor.Equals(before, after).Should().BeFalse();
        ModelChangePath.Decide(ModelChangeOrigin.Discovery, false, DescriptorDiff.Compute(before, after, DeviceType.Switch)).Kind
            .Should().Be(ModelChangePathKind.Structural);
    }

    [Fact]
    public void first_empty_descriptor_is_structural_on_discovery()
    {
        var diff = DescriptorDiff.Compute(null, new CapabilityAvailabilityDescriptor(DeviceType.Unknown, []), DeviceType.Switch);
        ModelChangePath.Decide(ModelChangeOrigin.Discovery, true, diff).Kind.Should().Be(ModelChangePathKind.Structural);
    }

    [Fact]
    public void Duplicate_channel_number_is_rejected()
    {
        var act = () => ChannelMatcher.Match(D(), D(Channels(new ChannelDeclaration(1, "x", "X"), new ChannelDeclaration(1, "y", "Y"))));
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void same_number_identity_change_persists_reported_identity_and_channel_labels()
    {
        var stored = D(Channels(new ChannelDeclaration(7, "endpoint-7", "Plug")));
        var incoming = D(Channels(new ChannelDeclaration(7, "other", "Socket")));

        var merged = ChannelMatcher.Match(stored, incoming).Descriptor;
        var capability = merged.Capabilities.Single();

        capability.Channels.Should().ContainSingle().Which.SourceId.Should().Be("other");
        capability.ChannelLabels.Should().ContainSingle().Which.Should().Be(new ChannelLabel(7, "Socket"));
        DescriptorDiff.Compute(stored, merged, DeviceType.Switch).Deltas
            .Should().ContainSingle(delta => delta.Kind == DescriptorDeltaKind.ChannelIdentityChanged);
    }

    [Fact]
    public void Channel_capability_without_declarations_is_rejected()
    {
        var incoming = D(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels"));

        var act = () => ChannelMatcher.Match(null, incoming);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void bootstrap_adopts_the_declared_identity_and_materializes_channel_labels()
    {
        var stored = D(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            ChannelLabels = [new ChannelLabel(7, "Plug")]
        });
        var incoming = D(Channels(new ChannelDeclaration(7, "endpoint-7", "Plug")));

        var merged = ChannelMatcher.Match(stored, incoming).Descriptor.Capabilities.Single();

        merged.Channels.Should().ContainSingle().Which.SourceId.Should().Be("endpoint-7");
        merged.ChannelLabels.Should().ContainSingle().Which.Should().Be(new ChannelLabel(7, "Plug"));
    }

    [Fact]
    public void Duplicate_ids_in_stored_descriptor_are_handled_deterministically()
    {
        var stored = D(Channels(new ChannelDeclaration(1, "duplicate", "A"), new ChannelDeclaration(2, "duplicate", "B")));
        var incoming = D(Channels(new ChannelDeclaration(1, null, "Changed A"), new ChannelDeclaration(2, null, "Changed B")));
        var match = () => ChannelMatcher.Match(stored, incoming);
        match.Should().NotThrow();
        var result = match();
        result.Descriptor.Capabilities[0].Channels!.Select(x => (x.Number, x.Label))
            .Should().BeEquivalentTo([(1, "Changed A"), (2, "Changed B")]);
    }

    [Fact]
    public void Canonical_hash_normalizes_channel_labels()
    {
        var labelled = D(new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        { ChannelLabels = [new ChannelLabel(1, "A"), new ChannelLabel(2, "B")] });
        var canonical = D(Channels(new ChannelDeclaration(1, null, "A"), new ChannelDeclaration(2, null, "B")));
        CanonicalDescriptor.Hash(labelled).Should().Be(CanonicalDescriptor.Hash(canonical));
    }

    [Fact]
    public void Empty_channels_fall_back_to_channel_labels_during_validation()
    {
        var capability = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        { Channels = [], ChannelLabels = [new(1, "A")] };
        var act = () => ChannelMatcher.Match(null, D(capability));
        act.Should().NotThrow();
    }

    [Fact]
    public void Duplicate_capability_keys_are_rejected_as_invalid_input()
    {
        var duplicateKeys = D(C("switch.x"), C("switch.x"));
        var act = () => DescriptorDiff.Compute(null, duplicateKeys, DeviceType.Switch);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Duplicate_channel_numbers_across_capabilities_are_rejected()
    {
        var duplicateNumbers = D(Channels(new ChannelDeclaration(1, "a", "A")),
            new CapabilityAvailability("switch.otherChannels", CapabilityKind.Channel, true, "Other")
            { Channels = [new(1, "b", "B")] });
        var act = () => ChannelMatcher.Match(null, duplicateNumbers);
        act.Should().Throw<ArgumentException>();
    }

    private static ChannelMemberDeclaration M(string member, bool controllable, double? min = null, double? max = null, double? step = null) =>
        new(member, controllable, min, max, step);

    private static CapabilityAvailabilityDescriptor Outlet(params ChannelMemberDeclaration[] members) =>
        new(DeviceType.Outlet,
        [
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, null, "Plug") { Members = members }],
            },
        ]);

    [Fact]
    public void A_narrower_range_on_a_channel_member_is_a_breaking_value_domain_change()
    {
        var diff = DescriptorDiff.Compute(
            Outlet(M("isOn", true), M("brightness", true, 0, 100, 1)),
            Outlet(M("isOn", true), M("brightness", true, 0, 80, 1)),
            DeviceType.Outlet);

        var delta = diff.Deltas.Should().ContainSingle().Subject;
        delta.Kind.Should().Be(DescriptorDeltaKind.ValueDomainChanged);
        delta.Key.Should().Be("outlet.channels[0].brightness");
        diff.Classification.Should().Be(DescriptorChangeClassification.Breaking);
    }

    [Fact]
    public void A_channel_member_that_appears_is_additive_and_one_that_disappears_is_breaking()
    {
        var withBrightness = Outlet(M("isOn", true), M("brightness", true, 0, 100, 1));
        var without = Outlet(M("isOn", true));

        DescriptorDiff.Compute(without, withBrightness, DeviceType.Outlet).Deltas.Single()
            .Should().Match<DescriptorDelta>(d => d.Kind == DescriptorDeltaKind.CapabilityAdded && d.Category == DescriptorDeltaCategory.Additive);
        DescriptorDiff.Compute(withBrightness, without, DeviceType.Outlet).Deltas.Single()
            .Should().Match<DescriptorDelta>(d => d.Kind == DescriptorDeltaKind.CapabilityRemoved && d.Category == DescriptorDeltaCategory.Breaking);
    }

    [Fact]
    public void The_order_of_channel_members_does_not_make_two_descriptors_differ()
    {
        CanonicalDescriptor.Equals(
            Outlet(M("isOn", true), M("brightness", true, 0, 100, 1)),
            Outlet(M("brightness", true, 0, 100, 1), M("isOn", true))).Should().BeTrue();
    }

    [Fact]
    public void A_range_change_on_a_channel_member_marks_the_channel_list_as_changed_for_the_references_that_use_it()
    {
        var diff = DescriptorDiff.Compute(
            Outlet(M("isOn", true), M("brightness", true, 0, 100, 1)),
            Outlet(M("isOn", true), M("brightness", true, 0, 80, 1)),
            DeviceType.Outlet);

        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, storedIsNull: false, diff).ChangedKeys
            .Should().Contain(["outlet.channels", "outlet.channels[0].brightness"]);
    }
}
