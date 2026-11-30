using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalOptionSemanticsTests
{
    [Fact]
    public void The_clean_mode_key_declares_the_standard_rvc_vocabulary()
    {
        CanonicalOptionSemantics.For("vacuum.fanSpeed").Should().Equal(
            "vacuum", "mop", "vacuum_then_mop", "deep_clean", "auto", "quick", "quiet", "low_noise",
            "low_energy", "vacation", "min", "max", "night", "day");
    }

    [Theory]
    [InlineData("vacuum.selectedAreas")]
    [InlineData("vacuum.currentArea")]
    [InlineData("light.effect")]
    public void A_key_without_a_vocabulary_declares_none(string key)
    {
        CanonicalOptionSemantics.For(key).Should().BeNull();
    }

    [Fact]
    public void Every_declared_vocabulary_is_distinct_and_names_a_real_catalog_key()
    {
        var catalogKeys = Reeve.Contracts.Devices.Canonical.Generated.CanonicalCapabilityCatalog.All
            .SelectMany(kvp => kvp.Value).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var (key, tokens) in CanonicalOptionSemantics.All)
        {
            catalogKeys.Should().Contain(key);
            tokens.Should().OnlyHaveUniqueItems();
        }
    }
}
