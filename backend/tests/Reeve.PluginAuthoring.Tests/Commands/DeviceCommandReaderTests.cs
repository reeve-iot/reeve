using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.PluginAuthoring.Tests.Commands;

public sealed class DeviceCommandReaderTests
{
    private const string KeyIsOn = "light.isOn";
    private const string KeyBrightness = "light.brightness";
    private const string KeyColorTemp = "light.colorTemperature";
    private const string KeyLockState = "lock.lockState";

    [Fact]
    public void EndToEnd_light_command_brightness_50_translates_to_wire_127()
    {
        var command = new DeviceCommand(DeviceType.Light, new[]
        {
            DeviceCommandValue.Number(KeyBrightness, 50.0),
            DeviceCommandValue.Toggle(KeyIsOn, true),
        });

        var reader = new DeviceCommandReader(command);

        var vendorBrightness = reader.GetNumberWire(
            KeyBrightness,
            percent => UnitConverters.PercentToVendorBrightness(percent));

        vendorBrightness.Should().Be(127,
            "50 % brightness translates to 127 on the 0–254 Zigbee scale (50/100×254 = 127)");
    }

    [Fact]
    public void EndToEnd_light_command_isOn_true_translates_to_wire_ON()
    {
        var command = new DeviceCommand(DeviceType.Light, new[]
        {
            DeviceCommandValue.Number(KeyBrightness, 50.0),
            DeviceCommandValue.Toggle(KeyIsOn, true),
        });

        var reader = new DeviceCommandReader(command);
        var toggleMap = WireMap.Toggle();

        var vendorIsOn = reader.GetToggleWire(KeyIsOn, toggleMap);

        vendorIsOn.Should().Be("ON",
            "canonical true for isOn must translate to the vendor wire value \"ON\" via the Toggle wire map");
    }

    [Fact]
    public void EndToEnd_light_command_isOn_false_translates_to_wire_OFF()
    {
        var command = DeviceCommand.Single(
            DeviceType.Light,
            DeviceCommandValue.Toggle(KeyIsOn, false));

        var reader = new DeviceCommandReader(command);
        var toggleMap = WireMap.Toggle();

        var wire = reader.GetToggleWire(KeyIsOn, toggleMap);

        wire.Should().Be("OFF");
    }

    [Fact]
    public void EndToEnd_colorTemperature_4000K_translates_to_mireds_250()
    {
        var command = DeviceCommand.Single(
            DeviceType.Light,
            DeviceCommandValue.Number(KeyColorTemp, 4000.0));

        var reader = new DeviceCommandReader(command);

        var mireds = reader.GetNumberWire(
            KeyColorTemp,
            kelvin => UnitConverters.KelvinToMireds(kelvin));

        mireds.Should().Be(250, "4000 K = 250 mireds (1e6/4000)");
    }

    [Fact]
    public void EndToEnd_lock_state_locked_translates_to_wire_LOCK_via_token_map()
    {
        var command = DeviceCommand.Single(
            DeviceType.Lock,
            DeviceCommandValue.Enum(KeyLockState, LockStateTokens.Locked));

        var reader = new DeviceCommandReader(command);

        var lockWireMap = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Map(LockStateTokens.Unlocked, "UNLOCK")
            .Build();

        var wireToken = reader.GetTokenWire(KeyLockState, lockWireMap);

        wireToken.Should().Be("LOCK",
            "canonical locked token must be translated to the vendor wire token \"LOCK\"");
    }

    [Fact]
    public void GetToggle_returns_canonical_bool_for_a_toggle_key()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, true));
        var reader = new DeviceCommandReader(command);

        reader.GetToggle(KeyIsOn).Should().BeTrue();
    }

    [Fact]
    public void GetToggle_returns_null_when_key_is_absent()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number(KeyBrightness, 80.0));
        var reader = new DeviceCommandReader(command);

        reader.GetToggle(KeyIsOn).Should().BeNull(
            "absent key must yield null — the reader must never guess a bool");
    }

    [Fact]
    public void GetToggle_returns_null_when_key_matches_but_kind_is_not_toggle()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number(KeyIsOn, 1.0));
        var reader = new DeviceCommandReader(command);

        reader.GetToggle(KeyIsOn).Should().BeNull(
            "a Number value at the same key must not be misread as a Toggle");
    }

    [Fact]
    public void GetToken_returns_canonical_token_for_an_enum_key()
    {
        var command = DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum(KeyLockState, LockStateTokens.Unlocked));
        var reader = new DeviceCommandReader(command);

        reader.GetToken(KeyLockState).Should().Be(LockStateTokens.Unlocked);
    }

    [Fact]
    public void GetToken_returns_null_when_key_is_absent()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, true));
        var reader = new DeviceCommandReader(command);

        reader.GetToken(KeyLockState).Should().BeNull();
    }

    [Fact]
    public void GetNumber_returns_canonical_double_for_a_number_key()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number(KeyBrightness, 75.0));
        var reader = new DeviceCommandReader(command);

        reader.GetNumber(KeyBrightness).Should().Be(75.0);
    }

    [Fact]
    public void GetNumber_returns_null_when_key_is_absent()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, true));
        var reader = new DeviceCommandReader(command);

        reader.GetNumber(KeyBrightness).Should().BeNull();
    }

    [Fact]
    public void Has_returns_true_for_a_present_key()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, false));
        var reader = new DeviceCommandReader(command);

        reader.Has(KeyIsOn).Should().BeTrue();
    }

    [Fact]
    public void Has_returns_false_for_an_absent_key()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, false));
        var reader = new DeviceCommandReader(command);

        reader.Has(KeyBrightness).Should().BeFalse();
    }

    [Fact]
    public void GetToggleWire_returns_null_when_key_absent()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number(KeyBrightness, 50.0));
        var reader = new DeviceCommandReader(command);

        reader.GetToggleWire(KeyIsOn, WireMap.Toggle()).Should().BeNull(
            "absent toggle key must yield null wire, not a guessed \"ON\" or \"OFF\"");
    }

    [Fact]
    public void GetTokenWire_returns_null_when_key_absent()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, true));
        var reader = new DeviceCommandReader(command);

        var wireMap = WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, "LOCK")
            .Build();

        reader.GetTokenWire(KeyLockState, wireMap).Should().BeNull(
            "absent enum key must yield null, never a guessed vendor token");
    }

    [Fact]
    public void GetNumberWire_returns_null_when_key_absent()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(KeyIsOn, true));
        var reader = new DeviceCommandReader(command);

        var result = reader.GetNumberWire<int>(
            KeyBrightness,
            percent => UnitConverters.PercentToVendorBrightness(percent));

        result.Should().BeNull("absent number key must yield null, never a default converted value");
    }
}
