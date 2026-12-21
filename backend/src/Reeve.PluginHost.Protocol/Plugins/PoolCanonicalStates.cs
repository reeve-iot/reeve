using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class PoolCanonicalStates
{
    private static readonly FrozenDictionary<DeviceType, JsonTypeInfo> Infos = new Dictionary<DeviceType, JsonTypeInfo>
    {
        [DeviceType.Switch] = PoolPluginJson.Default.SwitchDevice,
        [DeviceType.Light] = PoolPluginJson.Default.LightDevice,
        [DeviceType.Outlet] = PoolPluginJson.Default.OutletDevice,
        [DeviceType.Sensor] = PoolPluginJson.Default.SensorDevice,
        [DeviceType.Climate] = PoolPluginJson.Default.ClimateDevice,
        [DeviceType.Cover] = PoolPluginJson.Default.CoverDevice,
        [DeviceType.Lock] = PoolPluginJson.Default.LockDevice,
        [DeviceType.Fan] = PoolPluginJson.Default.FanDevice,
        [DeviceType.SmokeCoDetector] = PoolPluginJson.Default.SmokeCoDetectorDevice,
        [DeviceType.GasDetector] = PoolPluginJson.Default.GasDetectorDevice,
        [DeviceType.Valve] = PoolPluginJson.Default.ValveDevice,
        [DeviceType.Coordinator] = PoolPluginJson.Default.CoordinatorDevice,
        [DeviceType.Siren] = PoolPluginJson.Default.SirenDevice,
        [DeviceType.Humidifier] = PoolPluginJson.Default.HumidifierDevice,
        [DeviceType.WaterHeater] = PoolPluginJson.Default.WaterHeaterDevice,
        [DeviceType.Vacuum] = PoolPluginJson.Default.VacuumDevice,
        [DeviceType.MediaPlayer] = PoolPluginJson.Default.MediaPlayerDevice,
        [DeviceType.AlarmControlPanel] = PoolPluginJson.Default.AlarmControlPanelDevice,
        [DeviceType.Camera] = PoolPluginJson.Default.CameraDevice,
        [DeviceType.SceneController] = PoolPluginJson.Default.SceneControllerDevice,
        [DeviceType.Chime] = PoolPluginJson.Default.ChimeDevice,
        [DeviceType.Appliance] = PoolPluginJson.Default.ApplianceDevice,
        [DeviceType.AirPurifier] = PoolPluginJson.Default.AirPurifierDevice,
        [DeviceType.EvCharger] = PoolPluginJson.Default.EvChargerDevice,
    }.ToFrozenDictionary();

    public static PoolCanonicalState ToWire(CanonicalDevice state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var info = InfoFor(state.Type);
        if (info.Type != state.GetType())
        {
            throw NotCarried($"A {state.GetType().Name} cannot be sent as a {state.Type} state.");
        }

        try
        {
            return new PoolCanonicalState(state.Type, JsonSerializer.SerializeToElement(state, info), state.ReportedKeys?.ToList());
        }
        catch (JsonException exception)
        {
            throw NotCarried(PoolCallLimits.CutMessage($"A {state.Type} state cannot be written at {exception.Path ?? "$"}: {exception.Message}"));
        }
    }

    public static CanonicalDevice FromWire(PoolCanonicalState wire)
    {
        ArgumentNullException.ThrowIfNull(wire);
        var state = wire.State.Deserialize(InfoFor(wire.Type)) as CanonicalDevice
            ?? throw NotCarried($"The {wire.Type} state is empty.");
        return wire.ReportedKeys is null ? state : state with { ReportedKeys = wire.ReportedKeys.ToHashSet() };
    }

    private static JsonTypeInfo InfoFor(DeviceType type) =>
        Infos.TryGetValue(type, out var info) ? info : throw NotCarried($"The device type {type} has no canonical state record.");

    private static PoolCallException NotCarried(string message) => new(PluginCallCodes.ValueNotCarried, message);
}
