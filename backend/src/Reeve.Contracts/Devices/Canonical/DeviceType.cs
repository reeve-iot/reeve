using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>The single, closed canonical set of device types. Adding one is a deliberate core change, never a
/// plugin concern; the JSON wire form is the member-name string, while DB storage keeps the numeric ordinal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceType>))]
public enum DeviceType
{
    /// <summary>A wall switch (single or multi-gang), modelled by <see cref="SwitchDevice"/>.</summary>
    Switch = 0,

    /// <summary>A dimmable / colour-capable light, modelled by <see cref="LightDevice"/>.</summary>
    Light = 1,

    /// <summary>A smart plug / metered outlet (single or multi-gang), modelled by <see cref="OutletDevice"/>.</summary>
    Outlet = 2,

    /// <summary>A read-only environmental sensor, modelled by <see cref="SensorDevice"/>.</summary>
    Sensor = 3,

    /// <summary>A thermostat / TRV / HVAC controller, modelled by <see cref="ClimateDevice"/>.</summary>
    Climate = 4,

    /// <summary>A blind / shade / curtain / garage cover, modelled by <see cref="CoverDevice"/>.</summary>
    Cover = 5,

    /// <summary>A door lock, modelled by <see cref="LockDevice"/>.</summary>
    Lock = 6,

    /// <summary>A fan, modelled by <see cref="FanDevice"/>.</summary>
    Fan = 7,

    /// <summary>A combined smoke and/or carbon-monoxide detector, modelled by <see cref="SmokeCoDetectorDevice"/>.</summary>
    SmokeCoDetector = 8,

    /// <summary>A combustible / natural-gas leak detector, modelled by <see cref="GasDetectorDevice"/> — the
    /// <see cref="SmokeCoDetector"/> shape with gas semantics.</summary>
    GasDetector = 9,

    /// <summary>A water/gas/fluid valve (open/close actuator), modelled by <see cref="ValveDevice"/>.</summary>
    Valve = 10,

    /// <summary>A network coordinator / hub / gateway, modelled by <see cref="CoordinatorDevice"/>.</summary>
    Coordinator = 11,

    /// <summary>A siren / alarm sounder, modelled by <see cref="SirenDevice"/>.</summary>
    Siren = 12,

    /// <summary>A humidifier or dehumidifier, modelled by <see cref="HumidifierDevice"/>.</summary>
    Humidifier = 13,

    /// <summary>A water heater / boiler (on/off + current/target temperature + operating mode), modelled by <see cref="WaterHeaterDevice"/>.</summary>
    WaterHeater = 14,

    /// <summary>A robot vacuum cleaner, modelled by <see cref="VacuumDevice"/>.</summary>
    Vacuum = 15,

    /// <summary>A stateless scene controller / remote, modelled by <see cref="SceneControllerDevice"/>. Emits
    /// momentary device events only: no state capabilities and no persisted current value.</summary>
    SceneController = 16,

    /// <summary>A media player / streamer, modelled by <see cref="MediaPlayerDevice"/>. Typically a WiFi/cloud
    /// device, so the canonical + virtual-device path is the functional one.</summary>
    MediaPlayer = 17,

    /// <summary>An intruder-alarm control panel, modelled by <see cref="AlarmControlPanelDevice"/>. Writing the
    /// state Enum IS the arm/disarm command; the transitional tokens are read-back only.</summary>
    AlarmControlPanel = 18,

    /// <summary>Explicit fallback for a device whose type is not (yet) canonical. Has no per-type record and
    /// surfaces only its identity and any unmapped properties.</summary>
    Unknown = 19,

    /// <summary>A camera / video device, modelled by <see cref="CameraDevice"/>. Appended after
    /// <see cref="Unknown"/> because ordinals are the on-disk format and are append-only.</summary>
    Camera = 20
}
