using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class ChannelMemberStateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-21T10:00:00Z");

    private static CapabilityAvailabilityDescriptor Descriptor(DeviceType type, string listKey, params ChannelDeclaration[] channels) =>
        new(type, [new CapabilityAvailability(listKey, CapabilityKind.Channel, Controllable: true, Label: "Channels") { Channels = channels }]);

    private static CanonicalContracts.OutletDevice Outlet(params CanonicalContracts.OutletChannel[] channels) =>
        new(Guid.NewGuid(), "outlet-1", "Plug", true, Now, channels);

    private static CanonicalContracts.ApplianceDevice Fridge(params CanonicalContracts.ApplianceChannel[] channels) =>
        new(Guid.NewGuid(), "fridge-1", "Fridge", true, Now, "refrigerator", "idle") { Channels = channels };

    [Fact]
    public void An_outlet_channel_projects_its_brightness_beside_isOn()
    {
        var device = Outlet(new CanonicalContracts.OutletChannel(0, true) { Brightness = 40 });
        var descriptor = Descriptor(DeviceType.Outlet, "outlet.channels", new ChannelDeclaration(0, null, "Plug")
        {
            Members = [new("isOn", true), new("brightness", true, 0, 80, 1)],
        });

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(device), descriptor);

        map["outlet.channels[0].isOn"]!.Toggle.Should().BeTrue();
        map["outlet.channels[0].brightness"]!.Number.Should().Be(40);
    }

    [Fact]
    public void A_channel_without_members_keeps_exactly_isOn()
    {
        var device = Outlet(new CanonicalContracts.OutletChannel(0, true) { Brightness = 40 });
        var descriptor = Descriptor(DeviceType.Outlet, "outlet.channels", new ChannelDeclaration(0, null, "Plug"));

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(device), descriptor);

        map.Keys.Where(key => key.Contains(".channels[")).Should().Equal("outlet.channels[0].isOn");
    }

    [Fact]
    public void An_appliance_cabinet_projects_its_temperatures_and_exposes_no_isOn_it_did_not_declare()
    {
        var device = Fridge(new CanonicalContracts.ApplianceChannel(0, "Fridge")
        {
            TargetTemperature = 4, CurrentTemperature = 5.5, TemperatureLevel = "cool", IsOn = true,
        });
        var descriptor = Descriptor(DeviceType.Appliance, "appliance.channels", new ChannelDeclaration(0, null, "Fridge")
        {
            Members = [new("targetTemperature", true, 2, 8, 1), new("currentTemperature", false), new("temperatureLevel", true)],
        });

        var state = CanonicalDeviceStateReader.From(device).WithDescriptor(descriptor);
        var map = CanonicalDeviceStateMap.Build(state, descriptor);

        map["appliance.channels[0].targetTemperature"]!.Number.Should().Be(4);
        map["appliance.channels[0].currentTemperature"]!.Number.Should().Be(5.5);
        map["appliance.channels[0].temperatureLevel"]!.Text.Should().Be("cool");
        map.Should().NotContainKey("appliance.channels[0].isOn");
        state.IsChannelDeclared("appliance.channels[0].isOn").Should().BeFalse();
        state.IsChannelDeclared("appliance.channels[0].targetTemperature").Should().BeTrue();
        state.TryGetNumber("appliance.channels[0].isOn", out _).Should().BeFalse();
    }

    [Fact]
    public void An_appliance_channel_isOn_is_projected_when_declared()
    {
        var device = Fridge(new CanonicalContracts.ApplianceChannel(1, "Zone") { IsOn = true });
        var descriptor = Descriptor(DeviceType.Appliance, "appliance.channels",
            new ChannelDeclaration(1, null, "Zone") { Members = [new("isOn", true)] });

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(device), descriptor);

        map["appliance.channels[1].isOn"]!.Toggle.Should().BeTrue();
    }

    [Theory]
    [InlineData("outlet.channels[0].isOn", CapabilityKind.Toggle)]
    [InlineData("outlet.channels[0].brightness", CapabilityKind.Number)]
    [InlineData("appliance.channels[2].targetTemperature", CapabilityKind.Number)]
    [InlineData("appliance.channels[2].temperatureLevel", CapabilityKind.OpenEnum)]
    public void A_channel_member_key_knows_its_kind(string key, CapabilityKind expected)
    {
        var state = CanonicalDeviceStateReader.From(Outlet());

        state.GetKind(key).Should().Be(expected);
        PropertyTargets.TryResolveKey(key, out var entry).Should().BeTrue();
        entry!.Kind.Should().Be(expected);
    }

    [Theory]
    [InlineData("switch.channels[0].brightness")]
    [InlineData("scenecontroller.channels[0].isOn")]
    [InlineData("outlet.channels[0].power")]
    public void A_member_the_channel_does_not_list_is_not_a_property(string key)
    {
        PropertyTargets.TryResolveKey(key, out _).Should().BeFalse();
    }

    [Fact]
    public void A_channel_member_key_parses_to_its_root_number_and_member()
    {
        ChannelMemberKeys.TryParse("appliance.channels[3].temperatureLevel", out var root, out var number, out var member).Should().BeTrue();

        (root, number, member).Should().Be(("appliance", 3, "temperatureLevel"));
        ChannelMemberKeys.TryParse("outlet.brightness", out _, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void A_write_to_a_channel_member_is_judged_against_that_member_of_that_channel()
    {
        var descriptor = Descriptor(DeviceType.Appliance, "appliance.channels", new ChannelDeclaration(0, null, "Fridge")
        {
            Members = [new("targetTemperature", true, 2, 8, 1), new("currentTemperature", false)],
        });

        Reeve.Application.Devices.DeviceTargetReason.For(descriptor, "appliance.channels[0].targetTemperature", write: true).Should().BeNull();
        Reeve.Application.Devices.DeviceTargetReason.For(descriptor, "appliance.channels[0].currentTemperature", write: true)
            .Should().Be(DeviceModelFindingCodes.CapabilityControllabilityLost);
        Reeve.Application.Devices.DeviceTargetReason.For(descriptor, "appliance.channels[0].currentTemperature", write: false).Should().BeNull();
        Reeve.Application.Devices.DeviceTargetReason.For(descriptor, "appliance.channels[0].isOn", write: false)
            .Should().Be(DeviceModelFindingCodes.CapabilityMissing);
        Reeve.Application.Devices.DeviceTargetReason.For(descriptor, "appliance.channels[5].targetTemperature", write: true)
            .Should().Be(DeviceModelFindingCodes.ChannelMissing);
    }
}
