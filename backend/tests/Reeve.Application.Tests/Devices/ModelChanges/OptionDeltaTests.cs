using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class OptionDeltaTests
{
    private static CapabilityAvailabilityDescriptor Enum(string[]? tokens, string[]? optionTokens = null,
        string? unit = null) =>
        new(DeviceType.Switch, [new CapabilityAvailability("switch.mode", CapabilityKind.Enum, true, "Mode", tokens, unit)
            { Options = optionTokens?.Select(token => new CapabilityOption(token)).ToArray() }]);

    [Theory]
    [InlineData(new[] { "a" }, new[] { "a", "b" }, DescriptorDeltaKind.OptionAdded, DescriptorDeltaCategory.Additive)]
    [InlineData(new[] { "a", "b" }, new[] { "a" }, DescriptorDeltaKind.OptionRemoved, DescriptorDeltaCategory.Breaking)]
    [InlineData(new[] { "a", "b" }, new[] { "a", "c" }, DescriptorDeltaKind.OptionRemoved, DescriptorDeltaCategory.Breaking)]
    [InlineData(new[] { "a" }, null, DescriptorDeltaKind.AllowedTokensCleared, DescriptorDeltaCategory.Additive)]
    [InlineData(null, new[] { "a" }, DescriptorDeltaKind.AllowedTokensRestricted, DescriptorDeltaCategory.Breaking)]
    [InlineData(null, new string[0], DescriptorDeltaKind.AllowedTokensRestricted, DescriptorDeltaCategory.Breaking)]
    [InlineData(new string[0], null, DescriptorDeltaKind.AllowedTokensCleared, DescriptorDeltaCategory.Additive)]
    [InlineData(new[] { "a" }, new string[0], DescriptorDeltaKind.OptionRemoved, DescriptorDeltaCategory.Breaking)]
    [InlineData(new[] { "a" }, new[] { "A" }, DescriptorDeltaKind.OptionRemoved, DescriptorDeltaCategory.Breaking)]
    public void Allowed_token_change_reports_exactly_one_distinct_kind(string[]? before, string[]? after,
        DescriptorDeltaKind kind, DescriptorDeltaCategory category)
    {
        var diff = DescriptorDiff.Compute(Enum(before), Enum(after), DeviceType.Switch);

        var delta = diff.Deltas.Should().ContainSingle().Subject;
        delta.Kind.Should().Be(kind);
        delta.Category.Should().Be(category);
        delta.Key.Should().Be("switch.mode");
        diff.Classification.Should().Be(category == DescriptorDeltaCategory.Additive
            ? DescriptorChangeClassification.Additive : DescriptorChangeClassification.Breaking);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind.Should().Be(ModelChangePathKind.Passthrough);
    }

    [Fact]
    public void Option_metadata_change_reports_only_the_metadata_kind()
    {
        var diff = DescriptorDiff.Compute(Enum(["a"], ["a"]), Enum(["a"], ["a", "b"]), DeviceType.Switch);

        var delta = diff.Deltas.Should().ContainSingle().Subject;
        delta.Kind.Should().Be(DescriptorDeltaKind.OptionMetadataChanged);
        delta.Category.Should().Be(DescriptorDeltaCategory.Additive);
        diff.Classification.Should().Be(DescriptorChangeClassification.Additive);
        ModelChangePath.Decide(ModelChangeOrigin.CapabilitiesChanged, false, diff).Kind.Should().Be(ModelChangePathKind.Passthrough);
    }

    [Fact]
    public void Token_growth_with_a_unit_change_reports_the_domain_and_the_added_option()
    {
        var diff = DescriptorDiff.Compute(Enum(["a"], unit: "u"), Enum(["a", "b"], unit: "v"), DeviceType.Switch);

        diff.Deltas.Select(x => x.Kind).Should().BeEquivalentTo(
            [DescriptorDeltaKind.ValueDomainChanged, DescriptorDeltaKind.OptionAdded]);
        diff.Classification.Should().Be(DescriptorChangeClassification.Mixed);
    }

    [Fact]
    public void Token_growth_with_a_metadata_change_reports_both_kinds()
    {
        var diff = DescriptorDiff.Compute(Enum(["a"], ["a"]), Enum(["a", "b"], ["a", "b"]), DeviceType.Switch);

        diff.Deltas.Select(x => x.Kind).Should().BeEquivalentTo(
            [DescriptorDeltaKind.OptionAdded, DescriptorDeltaKind.OptionMetadataChanged]);
        diff.Classification.Should().Be(DescriptorChangeClassification.Additive);
    }
}
