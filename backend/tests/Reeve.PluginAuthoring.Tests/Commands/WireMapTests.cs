using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Tests.Commands;

public sealed class WireMapTests
{
    [Fact]
    public void Toggle_map_translates_canonical_true_to_ON()
    {
        var map = WireMap.Toggle();

        var result = map.ToWire(true);

        result.Should().Be("ON");
    }

    [Fact]
    public void Toggle_map_translates_canonical_false_to_OFF()
    {
        var map = WireMap.Toggle();

        var result = map.ToWire(false);

        result.Should().Be("OFF");
    }

    [Fact]
    public void Toggle_map_TryToWire_returns_true_and_wire_value_for_canonical_true()
    {
        var map = WireMap.Toggle();

        var found = map.TryToWire(true, out var wire);

        found.Should().BeTrue();
        wire.Should().Be("ON");
    }

    [Fact]
    public void Toggle_map_TryToWire_returns_true_and_wire_value_for_canonical_false()
    {
        var map = WireMap.Toggle();

        var found = map.TryToWire(false, out var wire);

        found.Should().BeTrue();
        wire.Should().Be("OFF");
    }

    [Fact]
    public void Toggle_map_accepts_custom_on_off_strings()
    {
        var map = WireMap.Toggle(on: "1", off: "0");

        map.ToWire(true).Should().Be("1");
        map.ToWire(false).Should().Be("0");
    }

    [Fact]
    public void Tokens_map_translates_canonical_locked_to_LOCK()
    {
        var map = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Map(LockStateTokens.Unlocked, "UNLOCK")
            .Build();

        var result = map.ToWire(LockStateTokens.Locked);

        result.Should().Be("LOCK");
    }

    [Fact]
    public void Tokens_map_translates_canonical_unlocked_to_UNLOCK()
    {
        var map = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Map(LockStateTokens.Unlocked, "UNLOCK")
            .Build();

        var result = map.ToWire(LockStateTokens.Unlocked);

        result.Should().Be("UNLOCK");
    }

    [Fact]
    public void Tokens_map_ToWire_throws_FormatException_for_unmapped_canonical_token()
    {
        var map = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Map(LockStateTokens.Unlocked, "UNLOCK")
            .Build();

        var act = () => map.ToWire(LockStateTokens.Jammed);

        act.Should().Throw<FormatException>(
            "ToWire must throw FormatException (not silently guess) for a canonical token with no declared wire form");
    }

    [Fact]
    public void Tokens_map_TryToWire_returns_false_for_unmapped_canonical_token()
    {
        var map = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Build();

        var found = map.TryToWire(LockStateTokens.Jammed, out _);

        found.Should().BeFalse();
    }

    [Fact]
    public void Tokens_map_builder_rejects_non_canonical_token_as_input()
    {
        var act = () => WireMap.Tokens(LockStateTokens.All)
            .Map("LOCK", "LOCK")
            .Build();

        act.Should().Throw<ArgumentException>(
            "canonical input side of a token wire map must be a *Tokens constant; vendor strings must not appear as inputs");
    }

    [Fact]
    public void Tokens_map_ToWireOrDefault_returns_fallback_for_unmapped_token()
    {
        var map = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Build();

        var result = map.ToWireOrDefault(LockStateTokens.Jammed, "UNKNOWN");

        result.Should().Be("UNKNOWN");
    }

    [Fact]
    public void Invert_reverses_an_inbound_EnumTokenMap_correctly()
    {
        var inbound = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Map("UNLOCK", LockStateTokens.Unlocked)
            .Build();

        var outbound = WireMap.Invert(inbound);

        outbound.ToWire(LockStateTokens.Locked).Should().Be("LOCK");
        outbound.ToWire(LockStateTokens.Unlocked).Should().Be("UNLOCK");
    }

    [Fact]
    public void Invert_throws_ArgumentException_when_map_is_not_invertible()
    {
        var nonInvertible = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCKED", LockStateTokens.Locked)
            .Map("LOCK", LockStateTokens.Locked)
            .Build();

        var act = () => WireMap.Invert(nonInvertible);

        act.Should().Throw<ArgumentException>(
            "Invert must throw when two vendor tokens share a canonical token — ambiguous reverse direction");
    }

    [Fact]
    public void Toggle_map_exposes_vendor_wire_values_as_outputs_and_canonical_bools_as_inputs()
    {
        var map = WireMap.Toggle();

        map.CanonicalValues.Should().BeEquivalentTo(new[] { true, false });

        map.WireValues.Should().BeEquivalentTo(new[] { "ON", "OFF" });
    }
}
