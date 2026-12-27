using Reeve.Application.Automations;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class AdjustHueBlock : IWorkflowBlockPlugin
{
    private const string ColorModeKey = "light.colorMode";
    private const string ColorTemperatureKey = "light.colorTemperature";
    private const double FullSaturation = 100d;
    private const double LeastVisibleSaturation = 1d;
    private const double Unchanged = 1e-9;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (!DevicePortInputs.TryReadId(inputs.GetValueOrDefault(AdjustHueBlockFactory.LightInput), out var deviceId))
            throw new ArgumentException(DevicePortInputs.Refusal(AdjustHueBlockFactory.LightInput));

        var delta = OptionalNumber(inputs, AdjustHueBlockFactory.DeltaInput)
            ?? throw new ArgumentException($"Input '{AdjustHueBlockFactory.DeltaInput}' is required.");
        var saturation = OptionalNumber(inputs, AdjustHueBlockFactory.SaturationInput);
        if (saturation is < 0d or > FullSaturation)
            throw new ArgumentException($"Input '{AdjustHueBlockFactory.SaturationInput}' must lie between 0 and 100.");

        var target = new PropertyRef(deviceId, AdjustHueBlockFactory.ColorKey);
        var reading = await PropertyBlockTargets.ReadDeviceAsync(target, context, cancellationToken);
        var recent = await RecentCommandedValue.ReadAsync(target, context, cancellationToken, ColorTemperatureKey);
        var reported = reading.State.GetValueOrDefault(target.Key)?.Color;
        var shown = recent is null ? (ShowsWhite(reading) ? null : reported) : recent.ColorValue;

        var (baseHue, baseSaturation) = HueAndSaturation(shown);
        var hue = ColorSpaces.Wrap(baseHue + delta);
        var used = saturation ?? (baseSaturation < LeastVisibleSaturation ? FullSaturation : baseSaturation);
        var (red, green, blue) = ColorSpaces.HsToRgb(hue, used);
        var color = new ColorValue(red, green, blue, shown?.Model ?? reported?.Model ?? DeclaredModel(reading), Hue: hue, Saturation: used);

        var alreadyReported = recent is null && shown is not null
            && Same(hue, ColorSpaces.Wrap(baseHue)) && Same(used, baseSaturation);
        if (!alreadyReported)
        {
            var deviceType = Enum.TryParse<DeviceType>(reading.Device.DeviceType, ignoreCase: true, out var type) ? type : DeviceType.Unknown;
            await PropertyBlockTargets.SendAsync(
                target, deviceType, DeviceCommandValue.Color(target.Key, color), context, cancellationToken);
        }

        return new Dictionary<string, object?> { [AdjustHueBlockFactory.HueOutput] = hue };
    }

    private static bool Same(double left, double right) => Math.Abs(left - right) < Unchanged;

    private static double? OptionalNumber(IReadOnlyDictionary<string, object?> inputs, string name) =>
        inputs.GetValueOrDefault(name) switch
        {
            null => null,
            double number when double.IsFinite(number) => number,
            var other => throw new ArgumentException($"Input '{name}' must be a finite Number, not {other}."),
        };

    private static (double Hue, double Saturation) HueAndSaturation(ColorValue? color) => color switch
    {
        null => (0d, 0d),
        { Hue: { } hue, Saturation: { } saturation } => (hue, saturation),
        _ => ColorSpaces.RgbToHs(color.Red, color.Green, color.Blue),
    };

    private static bool ShowsWhite(PropertyReading reading) =>
        reading.State.GetValueOrDefault(ColorModeKey)?.Text is "color_temp" or "white";

    private static ColorModel DeclaredModel(PropertyReading reading)
    {
        var active = reading.Device.Sources.First(source => source.Id == reading.Device.ActiveSourceId);
        var tokens = DeviceProjection.DeserializeAvailabilityDescriptor(active.CurrentState?.CapabilityDescriptorJson)?
            .Capabilities.FirstOrDefault(capability => capability.Key == ColorModeKey)?.AllowedTokens ?? [];
        return tokens.Contains("hs", StringComparer.Ordinal) ? ColorModel.HueSaturation
            : tokens.Contains("xy", StringComparer.Ordinal) ? ColorModel.Xy
            : ColorModel.Rgb;
    }
}

public sealed class AdjustHueBlockFactory : IWorkflowBlockFactory
{
    public const string LightInput = "Light";
    public const string DeltaInput = "Delta";
    public const string SaturationInput = "Saturation";
    public const string HueOutput = "Hue";
    public const string ColorKey = "light.color";

    public string BlockTypeId => "AdjustHue";
    public string DisplayName => "Adjust Hue";
    public string Description => "Turns a light's colour around the colour wheel.";
    public string Category => "Devices";
    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition(LightInput, LightInput, PortValueType.Of("LightDevice"), true),
        new BlockPortDefinition(DeltaInput, DeltaInput, PortValueType.Number, true),
        new BlockPortDefinition(SaturationInput, SaturationInput, PortValueType.Number, false),
    };

    public IReadOnlyCollection<BlockPortDefinition> Outputs => new[]
    {
        new BlockPortDefinition(HueOutput, HueOutput, PortValueType.Number, false),
    };

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => new[]
    {
        new BlockConfigFieldDefinition(LightInput, LightInput, ConfigFieldType.String, Required: false,
            Description: "The light whose colour to turn."),
        new BlockConfigFieldDefinition(DeltaInput, DeltaInput, ConfigFieldType.Number, Required: false,
            Description: "Degrees to turn the hue by; negative turns the other way."),
        new BlockConfigFieldDefinition(SaturationInput, SaturationInput, ConfigFieldType.Number, Required: false,
            Description: "Saturation from 0 to 100. Unset keeps the light's own; a white light gets 100."),
    };

    public IWorkflowBlockPlugin Create() => new AdjustHueBlock();
}
