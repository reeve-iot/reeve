using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.PluginAuthoring.Tests.Commands;

public sealed class CommandCanonicalHygieneTests
{
    [Fact]
    public void Enum_command_value_carries_canonical_token_not_vendor_string()
    {
        var value = DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked);

        value.TokenValue.Should().Be(LockStateTokens.Locked);

        value.TokenValue.Should().NotBe("LOCK",
            "the DeviceCommandValue must carry the canonical token (\"locked\"), " +
            "never the vendor wire token (\"LOCK\"); vendor strings are produced only by WireMap");
    }

    [Fact]
    public void Toggle_command_value_carries_a_canonical_bool_not_a_wire_string()
    {
        var value = DeviceCommandValue.Toggle("light.isOn", true);

        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();

        value.TokenValue.Should().BeNull("Toggle values must not store the vendor wire string as TokenValue");
        value.TextValue.Should().BeNull("Toggle values must not store the vendor wire string as TextValue");
    }

    [Fact]
    public void DeviceCommand_values_contain_only_canonical_tokens_and_never_vendor_strings()
    {
        var command = new DeviceCommand(DeviceType.Lock, new[]
        {
            DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked),
            DeviceCommandValue.Toggle("light.isOn", false),
            DeviceCommandValue.Number("light.brightness", 80.0),
        });

        var vendorStrings = new[] { "LOCK", "UNLOCK", "ON", "OFF", "1", "0", "true", "false" };

        foreach (var v in command.Values)
        {
            if (v.TokenValue is not null)
            {
                vendorStrings.Should().NotContain(v.TokenValue,
                    $"key \"{v.Key}\": TokenValue must be a canonical token, never a vendor wire string");
            }

            if (v.TextValue is not null)
            {
                vendorStrings.Should().NotContain(v.TextValue,
                    $"key \"{v.Key}\": TextValue must be canonical text, never a vendor wire string");
            }
        }
    }

    [Fact]
    public void Token_wire_map_vendor_strings_appear_only_in_WireValues_not_in_CanonicalValues()
    {
        var map = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Map(LockStateTokens.Unlocked, "UNLOCK")
            .Build();

        map.CanonicalValues.Should().NotContain("LOCK",
            "vendor wire token \"LOCK\" must not appear on the canonical input side of the wire map");
        map.CanonicalValues.Should().NotContain("UNLOCK",
            "vendor wire token \"UNLOCK\" must not appear on the canonical input side of the wire map");

        map.CanonicalValues.Should().BeEquivalentTo(
            new[] { LockStateTokens.Locked, LockStateTokens.Unlocked },
            "the canonical input side must carry only the canonical token constants that were mapped");

        map.WireValues.Should().BeEquivalentTo(new[] { "LOCK", "UNLOCK" });
    }

    [Fact]
    public void Token_wire_map_builder_rejects_vendor_string_as_canonical_input()
    {
        var act = () => WireMap.Tokens(LockStateTokens.All)
            .Map("LOCK", "LOCK_VENDOR")
            .Build();

        act.Should().Throw<ArgumentException>(
            "the builder must reject a vendor string as the canonical input side — " +
            "structural enforcement that prevents vendor vocabulary entering the command direction");
    }

    [Fact]
    public void Toggle_wire_map_canonical_inputs_are_bools_not_strings()
    {
        var map = WireMap.Toggle();

        map.CanonicalValues.Should().BeEquivalentTo(new[] { true, false },
            "the canonical input side of a toggle wire map must be exactly {{true, false}} — " +
            "never a vendor string like \"ON\"/\"OFF\"");
    }
}
