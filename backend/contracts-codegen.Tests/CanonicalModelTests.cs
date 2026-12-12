using AwesomeAssertions;
using Reeve.ContractsCodegen;
using Reeve.Contracts.Devices.Canonical;

namespace ContractsCodegen.Tests;

public sealed class CanonicalModelTests
{
    private static readonly IReadOnlyList<DeviceCatalog> Catalog = CanonicalModel.BuildCatalog();

    [Fact]
    public void Every_known_device_type_gets_a_catalog_with_capabilities()
    {
        Catalog.Should().NotBeEmpty();
        Catalog.Should().OnlyContain(c => c.Descriptors.Count > 0);
        Catalog.Select(c => c.DeviceType).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Descriptor_keys_are_prefixed_by_the_device_type_and_unique_within_it()
    {
        foreach (var catalog in Catalog)
        {
            var prefix = CanonicalModel.TypeKey(catalog.DeviceType) + ".";
            catalog.Descriptors.Should().OnlyContain(d => d.Key.StartsWith(prefix, StringComparison.Ordinal));
            catalog.Descriptors.Select(d => d.Key).Should().OnlyHaveUniqueItems();
        }
    }

    [Fact]
    public void Descriptors_map_every_supported_member_shape()
    {
        var kinds = Catalog.SelectMany(c => c.Descriptors).Select(d => d.Kind).Distinct().ToList();

        kinds.Should().Contain(CapabilityKind.Toggle)
            .And.Contain(CapabilityKind.Number)
            .And.Contain(CapabilityKind.Enum);
    }

    [Fact]
    public void Enum_descriptors_carry_their_allowed_tokens()
    {
        var enums = Catalog.SelectMany(c => c.Descriptors).Where(d => d.Kind == CapabilityKind.Enum).ToList();

        enums.Should().NotBeEmpty();
        enums.Should().OnlyContain(d => d.AllowedTokens != null && d.AllowedTokens.Count > 0);
    }

    [Fact]
    public void Number_descriptors_never_declare_an_inverted_range()
    {
        var numbers = Catalog.SelectMany(c => c.Descriptors).Where(d => d.Kind == CapabilityKind.Number);

        numbers.Where(d => d.Min.HasValue && d.Max.HasValue).Should().OnlyContain(d => d.Min <= d.Max);
    }

    [Fact]
    public void Descriptor_labels_are_humanized_member_names()
    {
        Catalog.SelectMany(c => c.Descriptors).Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Label) && char.IsUpper(d.Label[0]));
    }

    [Theory]
    [InlineData("OnOff", "onOff", "On off")]
    [InlineData("Brightness", "brightness", "Brightness")]
    public void Names_are_camel_cased_for_keys_and_humanized_for_labels(string pascal, string camel, string label)
    {
        CanonicalModel.CamelCase(pascal).Should().Be(camel);
        CanonicalModel.Humanize(pascal).Should().Be(label);
    }

    [Fact]
    public void A_token_class_without_an_All_member_is_refused()
    {
        var act = () => CanonicalModel.ReadAllTokens(typeof(string));

        act.Should().Throw<InvalidOperationException>();
    }
}
