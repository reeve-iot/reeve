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
    public void Boolean_members_map_to_toggles_and_numeric_members_to_numbers()
    {
        foreach (var catalog in Catalog)
        {
            var byKey = catalog.Descriptors.ToDictionary(d => d.Key);
            foreach (var member in CanonicalModel.EnumerateCapabilityMembers(catalog.RecordType))
            {
                var underlying = Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType;
                var key = $"{CanonicalModel.TypeKey(catalog.DeviceType)}.{CanonicalModel.CamelCase(member.Name)}";
                if (underlying == typeof(bool))
                {
                    byKey[key].Kind.Should().Be(CapabilityKind.Toggle);
                }
                else if (underlying == typeof(int) || underlying == typeof(double) || underlying == typeof(long))
                {
                    byKey[key].Kind.Should().Be(CapabilityKind.Number);
                }
            }
        }
    }

    [Fact]
    public void Labels_are_the_humanized_last_key_segment_except_for_channel_lists()
    {
        var descriptors = Catalog.SelectMany(c => c.Descriptors).Where(d => d.Kind != CapabilityKind.Channel);

        descriptors.Should().OnlyContain(d => d.Label == CanonicalModel.Humanize(d.Key.Substring(d.Key.LastIndexOf('.') + 1)));
    }

    [Fact]
    public void Enum_descriptors_carry_their_allowed_tokens()
    {
        var enums = Catalog.SelectMany(c => c.Descriptors).Where(d => d.Kind == CapabilityKind.Enum).ToList();

        enums.Should().NotBeEmpty();
        enums.Should().OnlyContain(d => d.AllowedTokens != null && d.AllowedTokens.Count > 0);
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
