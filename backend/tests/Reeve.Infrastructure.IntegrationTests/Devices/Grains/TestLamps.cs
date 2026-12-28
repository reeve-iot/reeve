using Reeve.Contracts.Devices.Canonical;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

internal static class TestLamps
{
    public static CanonicalContracts.LightDevice Light(
        int? brightness = null, ColorValue? color = null, string? colorMode = null, string? vendorMode = null) =>
        new(Guid.NewGuid(), "ext-light", "Lamp", Online: true, LastUpdateUtc: DeviceRows.Start, IsOn: true,
            Brightness: brightness, Color: color, ColorMode: colorMode,
            UnmappedProperties: vendorMode is null
                ? null
                : [new CanonicalContracts.CanonicalUnmappedProperty(
                    "vendor_mode", CanonicalContracts.UnmappedPropertyValueType.String, vendorMode, Writable: true)]);

    public static ColorValue Hue(double hue) => new(1, 2, 3, ColorModel.HueSaturation, Hue: hue, Saturation: 60);

    public static CapabilityAvailabilityDescriptor Descriptor() =>
        new(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power"),
            new CapabilityAvailability(
                "light.brightness", CapabilityKind.Number, true, "Brightness", Unit: "percent", Min: 0, Max: 100),
            new CapabilityAvailability("light.color", CapabilityKind.Color, true, "Colour"),
            new CapabilityAvailability("light.colorMode", CapabilityKind.OpenEnum, true, "Mode") { AllowedTokens = ["hs", "color_temp"] },
        ]);
}
