using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class ModelChangeClassificationTests
{
    private static CapabilityAvailability Channels(params ChannelDeclaration[] channels) =>
        new("switch.channels", CapabilityKind.Channel, true, "Channels") { Channels = channels };

    private static CapabilityAvailabilityDescriptor D(params CapabilityAvailability[] capabilities) =>
        new(DeviceType.Switch, capabilities);

    [Fact]
    public void identified_move_onto_a_null_id_stored_number_is_a_renumber_not_an_adoption()
    {
        var stored = D(Channels(new ChannelDeclaration(1, "x", "A"), new ChannelDeclaration(3, null, "B")));
        var incoming = D(Channels(new ChannelDeclaration(3, "x", "A")));
        var match = ChannelMatcher.Match(stored, incoming);
        match.Renumbered.Should().ContainKey(1).WhoseValue.Should().Be(3);
        match.HasAdoptedIds.Should().BeFalse();
        var diff = DescriptorDiff.Compute(stored, incoming, DeviceType.Switch);
        diff.Deltas.Should().ContainSingle(d => d.Kind == DescriptorDeltaKind.ChannelRenumbered && d.OldNumber == 1 && d.NewNumber == 3);
        diff.Deltas.Should().ContainSingle(d => d.Kind == DescriptorDeltaKind.ChannelRemoved && d.OldNumber == 3);
        diff.Deltas.Should().NotContain(d => d.Kind == DescriptorDeltaKind.ChannelLabelChanged);
    }

    [Fact]
    public void mixed_ids_move_is_renumber_plus_remove_plus_add()
    {
        var stored = D(Channels(new ChannelDeclaration(1, null, "A"), new ChannelDeclaration(2, "y", "B")));
        var incoming = D(Channels(new ChannelDeclaration(1, "y", "B"), new ChannelDeclaration(2, null, "C")));
        ChannelMatcher.Match(stored, incoming).Renumbered.Should().ContainKey(2).WhoseValue.Should().Be(1);
        var diff = DescriptorDiff.Compute(stored, incoming, DeviceType.Switch);
        diff.Deltas.Should().ContainSingle(d => d.Kind == DescriptorDeltaKind.ChannelRenumbered && d.OldNumber == 2 && d.NewNumber == 1);
        diff.Deltas.Should().ContainSingle(d => d.Kind == DescriptorDeltaKind.ChannelRemoved && d.OldNumber == 1);
        diff.Deltas.Should().ContainSingle(d => d.Kind == DescriptorDeltaKind.ChannelAdded && d.NewNumber == 2);
    }

    [Fact]
    public void changed_non_null_id_at_same_number_is_breaking_not_mixed()
    {
        var diff = DescriptorDiff.Compute(D(Channels(new ChannelDeclaration(1, "x", "X"))), D(Channels(new ChannelDeclaration(1, "y", "X"))), DeviceType.Switch);
        diff.Deltas.Should().ContainSingle(d => d.Kind == DescriptorDeltaKind.ChannelIdentityChanged);
        diff.Classification.Should().Be(DescriptorChangeClassification.Breaking);
    }

    [Fact]
    public void channel_capability_label_change_is_passthrough()
    {
        var before = D(Channels(new ChannelDeclaration(1, "x", "X")));
        var after = D(Channels(new ChannelDeclaration(1, "x", "X")) with { Label = "Relays" });
        var result = ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, DescriptorDiff.Compute(before, after, DeviceType.Switch));
        result.Kind.Should().Be(ModelChangePathKind.Passthrough);
        result.ChangedKeys.Should().Contain("switch.channels");
    }

    [Fact]
    public void mixed_capabilities_change_is_structural()
    {
        var diff = DescriptorDiff.Compute(D(new CapabilityAvailability("switch.old", CapabilityKind.Toggle, false, "Old")),
            D(new CapabilityAvailability("switch.new", CapabilityKind.Toggle, false, "New"), Channels(new ChannelDeclaration(1, "x", "X"))), DeviceType.Switch);
        diff.Classification.Should().Be(DescriptorChangeClassification.Mixed);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind.Should().Be(ModelChangePathKind.Structural);
    }
}
