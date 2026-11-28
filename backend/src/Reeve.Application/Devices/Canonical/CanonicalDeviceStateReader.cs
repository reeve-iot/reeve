using System.Text.Json;
using Reeve.Contracts.Serialization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.Canonical;

public static class CanonicalDeviceStateReader
{
    private static readonly JsonSerializerOptions StateSerializerOptions =
        JsonSerializerOptionsDefaults.CanonicalWire;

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
            var probe = typedStateJson.Deserialize<DiscriminatorProbe>(StateSerializerOptions);

            return probe.Type switch
            {
                CanonicalContracts.DeviceType.Switch => typedStateJson.Deserialize<CanonicalContracts.SwitchDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Light => typedStateJson.Deserialize<CanonicalContracts.LightDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Outlet => typedStateJson.Deserialize<CanonicalContracts.OutletDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Sensor => typedStateJson.Deserialize<CanonicalContracts.SensorDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Climate => typedStateJson.Deserialize<CanonicalContracts.ClimateDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Cover => typedStateJson.Deserialize<CanonicalContracts.CoverDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Lock => typedStateJson.Deserialize<CanonicalContracts.LockDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Fan => typedStateJson.Deserialize<CanonicalContracts.FanDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.SmokeCoDetector => typedStateJson.Deserialize<CanonicalContracts.SmokeCoDetectorDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.GasDetector => typedStateJson.Deserialize<CanonicalContracts.GasDetectorDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Valve => typedStateJson.Deserialize<CanonicalContracts.ValveDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Coordinator => typedStateJson.Deserialize<CanonicalContracts.CoordinatorDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Siren => typedStateJson.Deserialize<CanonicalContracts.SirenDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Humidifier => typedStateJson.Deserialize<CanonicalContracts.HumidifierDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.WaterHeater => typedStateJson.Deserialize<CanonicalContracts.WaterHeaterDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Vacuum => typedStateJson.Deserialize<CanonicalContracts.VacuumDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.MediaPlayer => typedStateJson.Deserialize<CanonicalContracts.MediaPlayerDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.AlarmControlPanel => typedStateJson.Deserialize<CanonicalContracts.AlarmControlPanelDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.Camera => typedStateJson.Deserialize<CanonicalContracts.CameraDevice>(StateSerializerOptions),
                CanonicalContracts.DeviceType.SceneController => typedStateJson.Deserialize<CanonicalContracts.SceneControllerDevice>(StateSerializerOptions),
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

    private readonly record struct DiscriminatorProbe(CanonicalContracts.DeviceType Type);
}
