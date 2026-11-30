using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Tests.Commands;

public sealed class DeviceCommandTests
{
    [Fact]
    public void Toggle_value_carries_bool_in_BoolValue_and_all_other_members_are_null()
    {
        var value = DeviceCommandValue.Toggle("light.isOn", true);

        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();

        value.TokenValue.Should().BeNull();
        value.NumberValue.Should().BeNull();
        value.TextValue.Should().BeNull();
        value.ColorValue.Should().BeNull();
    }

    [Fact]
    public void Toggle_value_false_carries_false_in_BoolValue_and_all_other_members_are_null()
    {
        var value = DeviceCommandValue.Toggle("light.isOn", false);

        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeFalse();
        value.TokenValue.Should().BeNull();
        value.NumberValue.Should().BeNull();
        value.TextValue.Should().BeNull();
        value.ColorValue.Should().BeNull();
    }

    [Fact]
    public void Enum_value_carries_canonical_token_in_TokenValue_and_all_other_members_are_null()
    {
        var value = DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked);

        value.Kind.Should().Be(CapabilityKind.Enum);
        value.TokenValue.Should().Be(LockStateTokens.Locked);

        value.BoolValue.Should().BeNull();
        value.NumberValue.Should().BeNull();
        value.TextValue.Should().BeNull();
        value.ColorValue.Should().BeNull();
    }

    [Fact]
    public void Number_value_carries_canonical_double_in_NumberValue_and_all_other_members_are_null()
    {
        var value = DeviceCommandValue.Number("light.brightness", 50.0);

        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(50.0);

        value.BoolValue.Should().BeNull();
        value.TokenValue.Should().BeNull();
        value.TextValue.Should().BeNull();
        value.ColorValue.Should().BeNull();
    }

    [Fact]
    public void Text_value_carries_opaque_string_in_TextValue_and_all_other_members_are_null()
    {
        var value = DeviceCommandValue.Text("device.label", "living room lamp");

        value.Kind.Should().Be(CapabilityKind.Text);
        value.TextValue.Should().Be("living room lamp");

        value.BoolValue.Should().BeNull();
        value.TokenValue.Should().BeNull();
        value.NumberValue.Should().BeNull();
        value.ColorValue.Should().BeNull();
    }

    [Fact]
    public void OpenEnum_value_carries_option_string_in_TextValue_and_all_other_members_are_null()
    {
        var value = DeviceCommandValue.OpenEnum("light.effect", "rainbow");

        value.Kind.Should().Be(CapabilityKind.OpenEnum);
        value.TextValue.Should().Be("rainbow");

        value.BoolValue.Should().BeNull();
        value.TokenValue.Should().BeNull();
        value.NumberValue.Should().BeNull();
        value.ColorValue.Should().BeNull();
    }

    [Fact]
    public void DeviceCommandReader_GetOpenEnumText_reads_OpenEnum_value()
    {
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.OpenEnum("light.effect", "colorloop"));
        var reader = new Reeve.PluginAuthoring.Commands.DeviceCommandReader(command);

        reader.GetOpenEnumText("light.effect").Should().Be("colorloop");
        reader.GetText("light.effect").Should().BeNull("GetText only matches Text kind, not OpenEnum");
    }

    [Fact]
    public void Color_value_carries_canonical_ColorValue_in_ColorValue_member_and_all_other_members_are_null()
    {
        var color = new ColorValue(255, 128, 0);
        var value = DeviceCommandValue.Color("light.color", color);

        value.Kind.Should().Be(CapabilityKind.Color);
        value.ColorValue.Should().Be(color);

        value.BoolValue.Should().BeNull();
        value.TokenValue.Should().BeNull();
        value.NumberValue.Should().BeNull();
        value.TextValue.Should().BeNull();
    }

    [Fact]
    public void DeviceCommand_carries_all_supplied_values_in_order()
    {
        var brightness = DeviceCommandValue.Number("light.brightness", 75.0);
        var isOn = DeviceCommandValue.Toggle("light.isOn", true);

        var command = new DeviceCommand(DeviceType.Light, new[] { brightness, isOn });

        command.DeviceType.Should().Be(DeviceType.Light);
        command.Values.Should().HaveCount(2);
        command.Values[0].Key.Should().Be("light.brightness");
        command.Values[1].Key.Should().Be("light.isOn");
    }

    [Fact]
    public void DeviceCommand_Single_factory_produces_single_value_command()
    {
        var value = DeviceCommandValue.Toggle("light.isOn", true);
        var command = DeviceCommand.Single(DeviceType.Light, value);

        command.DeviceType.Should().Be(DeviceType.Light);
        command.Values.Should().ContainSingle()
            .Which.Should().BeSameAs(value);
    }
}
