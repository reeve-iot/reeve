namespace Reeve.Mobile.Core.Devices;

public enum SoilMoistureLevel
{
    Dry,

    Low,

    Ok,

    Wet,
}

public static class SoilMoisture
{
    public const string CapabilityKey = "sensor.soilMoisture";

    private const double DryBelow = 20;
    private const double LowBelow = 40;
    private const double OkAtMost = 80;

    public static bool IsSoilMoisture(string? capabilityKey) =>
        string.Equals(capabilityKey, CapabilityKey, StringComparison.OrdinalIgnoreCase);

    public static SoilMoistureLevel Classify(double percent) => percent switch
    {
        < DryBelow => SoilMoistureLevel.Dry,
        < LowBelow => SoilMoistureLevel.Low,
        <= OkAtMost => SoilMoistureLevel.Ok,
        _ => SoilMoistureLevel.Wet,
    };
}
