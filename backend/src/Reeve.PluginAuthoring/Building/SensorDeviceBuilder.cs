using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Fluent builder for a canonical read-only <see cref="SensorDevice"/>. Each parameter is named after its canonical
/// unit; convert vendor readings first, e.g. kW or mV through <see cref="Units.PowerMetricConverters"/>.</summary>
public sealed class SensorDeviceBuilder : CanonicalDeviceBuilderBase<SensorDeviceBuilder>
{
    private double? _temperature;
    private double? _humidity;
    private double? _illuminance;
    private double? _pressure;
    private bool? _motionDetected;
    private double? _batteryLevel;
    private bool? _batteryLow;
    private int? _linkQuality;
    private bool? _contactOpen;
    private double? _co2;
    private double? _voc;
    private double? _pm1;
    private double? _pm25;
    private double? _pm10;
    private double? _formaldehyde;
    private double? _airQualityIndex;
    private double? _soilMoisture;
    private double? _noise;
    private double? _uvIndex;
    private double? _power;
    private double? _energy;
    private double? _voltage;
    private double? _current;
    private bool? _occupancyDetected;
    private bool? _presenceDetected;
    private bool? _leakDetected;
    private bool? _vibrationDetected;
    private bool? _tamperDetected;
    private bool? _gasDetected;
    private double? _flow;
    private double? _carbonMonoxide;
    private double? _nitrogenDioxide;
    private double? _ozone;
    private double? _radon;

    internal SensorDeviceBuilder(Guid id, string sourceId, string friendlyName)
        : base(id, sourceId, friendlyName)
    {
    }

    /// <summary>Sets the temperature in degrees Celsius (<c>sensor.temperature</c>).</summary>
    public SensorDeviceBuilder WithTemperature(double? celsius)
    {
        _temperature = celsius;
        return this;
    }

    /// <summary>Sets the relative humidity, 0-100 % (<c>sensor.humidity</c>).</summary>
    public SensorDeviceBuilder WithHumidity(double? percent)
    {
        _humidity = percent;
        return this;
    }

    /// <summary>Sets the illuminance in lux (<c>sensor.illuminance</c>).</summary>
    public SensorDeviceBuilder WithIlluminance(double? lux)
    {
        _illuminance = lux;
        return this;
    }

    /// <summary>Sets the air pressure in hectopascals (<c>sensor.pressure</c>).</summary>
    public SensorDeviceBuilder WithPressure(double? hectopascals)
    {
        _pressure = hectopascals;
        return this;
    }

    /// <summary>Sets whether motion is detected (<c>sensor.motionDetected</c>).</summary>
    public SensorDeviceBuilder WithMotionDetected(bool? detected)
    {
        _motionDetected = detected;
        return this;
    }

    /// <summary>Sets the battery level, 0-100 %, and the low-battery flag; a null argument omits that reading.</summary>
    public SensorDeviceBuilder WithBattery(double? levelPercent = null, bool? low = null)
    {
        _batteryLevel = levelPercent;
        _batteryLow = low;
        return this;
    }

    /// <summary>Sets the radio link quality, 0-255 (<c>sensor.linkQuality</c>).</summary>
    public SensorDeviceBuilder WithLinkQuality(int? linkQuality)
    {
        _linkQuality = linkQuality;
        return this;
    }

    /// <summary>Sets whether the door or window is open (<c>sensor.contactOpen</c>); true means open.</summary>
    public SensorDeviceBuilder WithContactOpen(bool? open)
    {
        _contactOpen = open;
        return this;
    }

    /// <summary>Sets the CO₂ concentration in ppm (<c>sensor.co2</c>).</summary>
    public SensorDeviceBuilder WithCo2(double? partsPerMillion)
    {
        _co2 = partsPerMillion;
        return this;
    }

    /// <summary>Sets the VOC concentration in µg/m³ (<c>sensor.voc</c>).</summary>
    public SensorDeviceBuilder WithVoc(double? microgramsPerCubicMeter)
    {
        _voc = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the concentration of particles up to 1 µm, in µg/m³ (<c>sensor.pm1</c>).</summary>
    public SensorDeviceBuilder WithPm1(double? microgramsPerCubicMeter)
    {
        _pm1 = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the concentration of particles up to 2.5 µm, in µg/m³ (<c>sensor.pm25</c>).</summary>
    public SensorDeviceBuilder WithPm25(double? microgramsPerCubicMeter)
    {
        _pm25 = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the concentration of particles up to 10 µm, in µg/m³ (<c>sensor.pm10</c>).</summary>
    public SensorDeviceBuilder WithPm10(double? microgramsPerCubicMeter)
    {
        _pm10 = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the formaldehyde concentration in µg/m³ (<c>sensor.formaldehyde</c>).</summary>
    public SensorDeviceBuilder WithFormaldehyde(double? microgramsPerCubicMeter)
    {
        _formaldehyde = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the air quality index (<c>sensor.airQualityIndex</c>).</summary>
    public SensorDeviceBuilder WithAirQualityIndex(double? index)
    {
        _airQualityIndex = index;
        return this;
    }

    /// <summary>Sets the soil moisture, 0-100 % (<c>sensor.soilMoisture</c>).</summary>
    public SensorDeviceBuilder WithSoilMoisture(double? percent)
    {
        _soilMoisture = percent;
        return this;
    }

    /// <summary>Sets the noise level in decibels (<c>sensor.noise</c>).</summary>
    public SensorDeviceBuilder WithNoise(double? decibels)
    {
        _noise = decibels;
        return this;
    }

    /// <summary>Sets the UV index (<c>sensor.uvIndex</c>).</summary>
    public SensorDeviceBuilder WithUvIndex(double? index)
    {
        _uvIndex = index;
        return this;
    }

    /// <summary>Sets the energy-meter readings — watts, watt-hours, volts, amperes; any combination may be supplied
    /// and a null argument omits that reading.</summary>
    public SensorDeviceBuilder WithPower(double? watts = null, double? wattHours = null, double? volts = null, double? amperes = null)
    {
        _power = watts;
        _energy = wattHours;
        _voltage = volts;
        _current = amperes;
        return this;
    }

    /// <summary>Sets whether occupancy is detected (<c>sensor.occupancyDetected</c>).</summary>
    public SensorDeviceBuilder WithOccupancyDetected(bool? detected)
    {
        _occupancyDetected = detected;
        return this;
    }

    /// <summary>Sets whether presence is detected (<c>sensor.presenceDetected</c>).</summary>
    public SensorDeviceBuilder WithPresenceDetected(bool? detected)
    {
        _presenceDetected = detected;
        return this;
    }

    /// <summary>Sets whether a leak is detected (<c>sensor.leakDetected</c>).</summary>
    public SensorDeviceBuilder WithLeakDetected(bool? detected)
    {
        _leakDetected = detected;
        return this;
    }

    /// <summary>Sets whether vibration is detected (<c>sensor.vibrationDetected</c>).</summary>
    public SensorDeviceBuilder WithVibrationDetected(bool? detected)
    {
        _vibrationDetected = detected;
        return this;
    }

    /// <summary>Sets whether tampering is detected (<c>sensor.tamperDetected</c>).</summary>
    public SensorDeviceBuilder WithTamperDetected(bool? detected)
    {
        _tamperDetected = detected;
        return this;
    }

    /// <summary>Sets whether gas is detected (<c>sensor.gasDetected</c>).</summary>
    public SensorDeviceBuilder WithGasDetected(bool? detected)
    {
        _gasDetected = detected;
        return this;
    }

    /// <summary>Sets the volumetric flow rate in m³/h (<c>sensor.flow</c>).</summary>
    public SensorDeviceBuilder WithFlow(double? cubicMetersPerHour)
    {
        _flow = cubicMetersPerHour;
        return this;
    }

    /// <summary>Sets the carbon monoxide concentration in ppm (<c>sensor.carbonMonoxide</c>).</summary>
    public SensorDeviceBuilder WithCarbonMonoxide(double? partsPerMillion)
    {
        _carbonMonoxide = partsPerMillion;
        return this;
    }

    /// <summary>Sets the nitrogen dioxide concentration in µg/m³ (<c>sensor.nitrogenDioxide</c>).</summary>
    public SensorDeviceBuilder WithNitrogenDioxide(double? microgramsPerCubicMeter)
    {
        _nitrogenDioxide = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the ozone concentration in µg/m³ (<c>sensor.ozone</c>).</summary>
    public SensorDeviceBuilder WithOzone(double? microgramsPerCubicMeter)
    {
        _ozone = microgramsPerCubicMeter;
        return this;
    }

    /// <summary>Sets the radon activity concentration in Bq/m³ (<c>sensor.radon</c>).</summary>
    public SensorDeviceBuilder WithRadon(double? becquerelsPerCubicMeter)
    {
        _radon = becquerelsPerCubicMeter;
        return this;
    }

    /// <summary>Builds the canonical <see cref="SensorDevice"/>.</summary>
    /// <returns>A real <see cref="SensorDevice"/> instance carrying the configured readings.</returns>
    public SensorDevice Build() =>
        new(Id, SourceId, FriendlyName, OnlineValue, LastUpdateUtcValue,
            Temperature: _temperature, Humidity: _humidity, Illuminance: _illuminance, Pressure: _pressure,
            MotionDetected: _motionDetected, BatteryLevel: _batteryLevel, BatteryLow: _batteryLow,
            LinkQuality: _linkQuality, UnmappedProperties: UnmappedOrNull, ContactOpen: _contactOpen,
            Co2: _co2, Voc: _voc, Pm1: _pm1, Pm25: _pm25, Pm10: _pm10, Formaldehyde: _formaldehyde,
            AirQualityIndex: _airQualityIndex, SoilMoisture: _soilMoisture, Noise: _noise, UvIndex: _uvIndex,
            Power: _power, Energy: _energy, Voltage: _voltage, Current: _current,
            OccupancyDetected: _occupancyDetected, PresenceDetected: _presenceDetected, LeakDetected: _leakDetected,
            VibrationDetected: _vibrationDetected, TamperDetected: _tamperDetected, GasDetected: _gasDetected)
        {
            Flow = _flow, CarbonMonoxide = _carbonMonoxide, NitrogenDioxide = _nitrogenDioxide, Ozone = _ozone, Radon = _radon,
        };
}
