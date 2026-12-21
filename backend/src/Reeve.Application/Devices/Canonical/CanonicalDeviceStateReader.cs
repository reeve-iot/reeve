using System.Text.Json;
using Reeve.Application.Serialization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.Canonical;

public static class CanonicalDeviceStateReader
{
    public static CanonicalDeviceState? Read(LogicalDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);

        var typedStateJson = device.CurrentState?.TypedStateJson;
        if (typedStateJson is null)
        {
            return null;
        }

        var canonical = DeserializeCanonical(typedStateJson);
        return canonical is null ? null : new CanonicalDeviceState(canonical,
            DeserializeDescriptor(device.CurrentState?.CapabilityDescriptorJson));
    }

    public static CanonicalDeviceState? Read(DeviceSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var typedStateJson = source.CurrentState?.TypedStateJson;
        if (typedStateJson is null)
        {
            return null;
        }

        return ReadTypedState(typedStateJson, DeserializeDescriptor(source.CurrentState?.CapabilityDescriptorJson));
    }

    public static CanonicalDeviceState? ReadTypedState(
        JsonDocument? typedStateJson,
        CapabilityAvailabilityDescriptor? descriptor = null)
    {
        if (typedStateJson is null) return null;
        var canonical = DeserializeCanonical(typedStateJson);
        return canonical is null ? null : new CanonicalDeviceState(canonical, descriptor);
    }

    public static CanonicalDeviceState From(
        CanonicalContracts.CanonicalDevice canonical,
        CapabilityAvailabilityDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        return new CanonicalDeviceState(canonical, descriptor);
    }

    public static bool TryRead(LogicalDevice device, out CanonicalDeviceState state)
    {
        var read = Read(device);
        if (read is null)
        {
            state = default!;
            return false;
        }

        state = read;
        return true;
    }

    private static CanonicalContracts.CanonicalDevice? DeserializeCanonical(JsonDocument typedStateJson)
    {
        try
        {
            var probe = typedStateJson.Deserialize(CanonicalWireJsonContext.Default.CanonicalDeviceDiscriminator);

            return probe.Type switch
            {
                CanonicalContracts.DeviceType.Switch => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.SwitchDevice),
                CanonicalContracts.DeviceType.Light => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.LightDevice),
                CanonicalContracts.DeviceType.Outlet => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.OutletDevice),
                CanonicalContracts.DeviceType.Sensor => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.SensorDevice),
                CanonicalContracts.DeviceType.Climate => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.ClimateDevice),
                CanonicalContracts.DeviceType.Cover => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.CoverDevice),
                CanonicalContracts.DeviceType.Lock => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.LockDevice),
                CanonicalContracts.DeviceType.Fan => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.FanDevice),
                CanonicalContracts.DeviceType.SmokeCoDetector => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.SmokeCoDetectorDevice),
                CanonicalContracts.DeviceType.GasDetector => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.GasDetectorDevice),
                CanonicalContracts.DeviceType.Valve => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.ValveDevice),
                CanonicalContracts.DeviceType.Coordinator => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.CoordinatorDevice),
                CanonicalContracts.DeviceType.Siren => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.SirenDevice),
                CanonicalContracts.DeviceType.Humidifier => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.HumidifierDevice),
                CanonicalContracts.DeviceType.WaterHeater => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.WaterHeaterDevice),
                CanonicalContracts.DeviceType.Vacuum => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.VacuumDevice),
                CanonicalContracts.DeviceType.MediaPlayer => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.MediaPlayerDevice),
                CanonicalContracts.DeviceType.AlarmControlPanel => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.AlarmControlPanelDevice),
                CanonicalContracts.DeviceType.Camera => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.CameraDevice),
                CanonicalContracts.DeviceType.Chime => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.ChimeDevice),
                CanonicalContracts.DeviceType.Appliance => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.ApplianceDevice),
                CanonicalContracts.DeviceType.AirPurifier => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.AirPurifierDevice),
                CanonicalContracts.DeviceType.EvCharger => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.EvChargerDevice),
                CanonicalContracts.DeviceType.SceneController => typedStateJson.Deserialize(CanonicalWireJsonContext.Default.SceneControllerDevice),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CapabilityAvailabilityDescriptor? DeserializeDescriptor(JsonDocument? descriptorJson) =>
        CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(descriptorJson);

}
