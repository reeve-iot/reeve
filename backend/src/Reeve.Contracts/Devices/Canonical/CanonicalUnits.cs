namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Closed set of canonical units for numeric capabilities. Every value is converted by the plugin from
/// the vendor's unit before it leaves the driver — no code above the driver ever sees a vendor unit.</summary>
public static class CanonicalUnits
{
    /// <summary>Degrees Celsius — the canonical temperature unit.</summary>
    public const string Celsius = "celsius";

    /// <summary>Percent (0–100) — brightness, position, relative humidity, battery level.</summary>
    public const string Percent = "percent";

    /// <summary>Colour temperature in kelvin, the canonical unit — plugins convert vendor mireds
    /// (<c>1e6 / mired</c>) into kelvin.</summary>
    public const string Kelvin = "kelvin";

    /// <summary>Watts — active power.</summary>
    public const string Watt = "watt";

    /// <summary>Watt-hours — accumulated energy.</summary>
    public const string WattHour = "watt_hour";

    /// <summary>Volts — voltage.</summary>
    public const string Volt = "volt";

    /// <summary>Amperes — current.</summary>
    public const string Ampere = "ampere";

    /// <summary>Lux — illuminance.</summary>
    public const string Lux = "lux";

    /// <summary>Hectopascals — atmospheric pressure.</summary>
    public const string Hectopascal = "hectopascal";

    /// <summary>Parts per million — gas concentration (e.g. CO).</summary>
    public const string PartsPerMillion = "ppm";

    /// <summary>Degrees of arc — tilt angle.</summary>
    public const string Degree = "degree";

    /// <summary>Dimensionless link-quality indicator (vendor-normalised by the plugin into 0–255 LQI semantics).</summary>
    public const string LinkQuality = "lqi";

    /// <summary>Minutes — durations such as boost time.</summary>
    public const string Minute = "minute";

    /// <summary>Days — durations such as away-preset length.</summary>
    public const string Day = "day";

    /// <summary>Dimensionless count — discrete quantities such as a coordinator's paired-device count.</summary>
    public const string Count = "count";

    /// <summary>Micrograms per cubic metre — particulate-matter and VOC/formaldehyde air-quality concentration.</summary>
    public const string MicrogramPerCubicMeter = "microgram_per_cubic_meter";

    /// <summary>Decibels — sound pressure / noise level.</summary>
    public const string Decibel = "decibel";

    /// <summary>Dimensionless index — air quality index, UV index, and similar unitless scales.</summary>
    public const string Index = "index";

    /// <summary>Seconds — durations such as a light transition time or a siren alert duration.</summary>
    public const string Second = "second";

    /// <summary>Frames per second — the camera's current encode/capture rate (<c>camera.frameRate</c>).</summary>
    public const string FramesPerSecond = "fps";

    /// <summary>Cubic metres per hour — volumetric flow rate (<c>sensor.flow</c>).</summary>
    public const string CubicMeterPerHour = "cubic_meter_per_hour";

    /// <summary>Becquerels per cubic metre — radon activity concentration (<c>sensor.radon</c>).</summary>
    public const string BecquerelPerCubicMeter = "becquerel_per_cubic_meter";
}
