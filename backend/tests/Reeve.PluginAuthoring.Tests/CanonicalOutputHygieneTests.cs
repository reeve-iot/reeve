using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Tests;

public sealed class CanonicalOutputHygieneTests
{
    [Fact]
    public void Validated_rejects_a_vendor_string_as_a_canonical_target()
    {
        var act = () => EnumTokenMap.Validated(LockStateTokens.All).Map("LOCK", "LOCK").Build();

        act.Should().Throw<ArgumentException>(
            "Validated() must reject a non-canonical canonical-side target — the enforcement mechanism");
    }

    [Fact]
    public void Validated_rejects_an_arbitrary_non_canonical_target()
    {
        var act = () => EnumTokenMap.Validated(LockStateTokens.All)
            .Map("some_vendor", "definitely_not_canonical")
            .Build();

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Built_map_translates_vendor_input_and_never_echoes_a_vendor_token_into_its_outputs()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Map("UNLOCK", LockStateTokens.Unlocked)
            .Build();

        map.Map("LOCK").Should().Be(LockStateTokens.Locked);
        map.Map("UNLOCK").Should().Be(LockStateTokens.Unlocked);

        map.VendorValues.Should().BeEquivalentTo(new[] { "LOCK", "UNLOCK" });
        map.CanonicalValues.Should().NotContain("LOCK").And.NotContain("UNLOCK");
        map.CanonicalValues.Should().BeEquivalentTo(new[] { LockStateTokens.Locked, LockStateTokens.Unlocked });
    }
}
