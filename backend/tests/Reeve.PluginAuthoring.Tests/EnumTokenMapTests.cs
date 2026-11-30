using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Tests;

public sealed class EnumTokenMapTests
{
    [Fact]
    public void Lock_map_LOCK_returns_LockStateTokens_Locked_constant()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Map("UNLOCK", LockStateTokens.Unlocked)
            .Build();

        var gotLocked = map.TryMap("LOCK", out var canonicalLocked);

        gotLocked.Should().BeTrue();
        canonicalLocked.Should().Be(LockStateTokens.Locked,
            because: "LOCK must yield the canonical LockStateTokens.Locked constant, not the vendor string");
    }

    [Fact]
    public void Lock_map_UNLOCK_returns_LockStateTokens_Unlocked_constant()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Map("UNLOCK", LockStateTokens.Unlocked)
            .Build();

        map.Map("UNLOCK").Should().Be(LockStateTokens.Unlocked);
    }

    [Fact]
    public void Lock_map_canonical_side_equals_contract_constant_not_a_vendor_string()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Build();

        map.Map("LOCK").Should().Be(LockStateTokens.Locked)
            .And.NotBe("LOCK",
                because: "The map must return a canonical token (locked), never the vendor input string (LOCK)");
    }

    [Fact]
    public void Validated_Map_throws_ArgumentException_when_canonical_target_is_not_in_Tokens_All()
    {
        var builder = EnumTokenMap.Validated(LockStateTokens.All);

        var act = () => builder.Map("LOCK", "LOCK");

        act.Should().Throw<ArgumentException>(
            because: "Validated() must reject a canonical target that is not in the supplied *Tokens.All set");
    }

    [Fact]
    public void Validated_Map_throws_for_completely_unknown_canonical_target()
    {
        var builder = EnumTokenMap.Validated(LockStateTokens.All);

        var act = () => builder.Map("SOME_VENDOR_TOKEN", "not_a_lock_token");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Build_throws_when_no_pairs_declared()
    {
        var act = () => EnumTokenMap.Validated(LockStateTokens.All).Build();

        act.Should().Throw<InvalidOperationException>(
            because: "A map with zero pairs is meaningless and should be rejected at construction");
    }

    [Fact]
    public void TryMap_returns_false_for_vendor_value_not_in_map()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Build();

        var found = map.TryMap("UNKNOWN_VENDOR_STATE", out var canonical);

        found.Should().BeFalse();
        canonical.Should().BeNull(because: "out parameter is default when not found");
    }

    [Fact]
    public void Map_strict_throws_FormatException_for_unmapped_vendor_value()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Build();

        var act = () => map.Map("NOT_IN_MAP");

        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void MapOrDefault_returns_fallback_for_unmapped_vendor_value()
    {
        var map = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Build();

        var result = map.MapOrDefault("UNKNOWN", LockStateTokens.Unknown);

        result.Should().Be(LockStateTokens.Unknown,
            because: "MapOrDefault should produce the supplied fallback canonical token for unknowns");
    }

    [Fact]
    public void Unvalidated_map_returns_declared_canonical_output_for_vendor_input()
    {
        var map = EnumTokenMap.Unvalidated()
            .Map("heat", ClimateModeTokens.Heat)
            .Map("cool", ClimateModeTokens.Cool)
            .Build();

        map.Map("heat").Should().Be(ClimateModeTokens.Heat);
        map.Map("cool").Should().Be(ClimateModeTokens.Cool);
    }

    [Fact]
    public void Map_throws_ArgumentException_for_duplicate_vendor_token()
    {
        var builder = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked);

        var act = () => builder.Map("LOCK", LockStateTokens.Unlocked);

        act.Should().Throw<ArgumentException>(
            because: "The same vendor token cannot be declared twice");
    }
}
