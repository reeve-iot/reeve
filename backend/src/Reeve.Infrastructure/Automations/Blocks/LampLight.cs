using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Automations.Blocks;

internal abstract record LampLight
{
    public const string ColorKey = "light.color";
    public const string TemperatureKey = "light.colorTemperature";
    private const string ModeKey = "light.colorMode";

    private LampLight()
    {
    }

    public static LampLight Of(DeviceCommandValue? newestLightCommand, PropertyReading reading) => newestLightCommand switch
    {
        { Key: ColorKey } command => new Colour(command.ColorValue),
        { Key: TemperatureKey } => new White(),
        _ => reading.State.GetValueOrDefault(ModeKey)?.Text switch
        {
            null => new Unreported(),
            "color_temp" or "white" => new White(),
            _ => new Colour(null),
        },
    };

    public sealed record Colour(ColorValue? Commanded) : LampLight;

    public sealed record White : LampLight;

    public sealed record Unreported : LampLight;
}
