using System.Text.Json;
using System.Text.Json.Serialization;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Serialization;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(CanonicalDeviceDiscriminator))]
[JsonSerializable(typeof(CanonicalContracts.SwitchDevice))]
[JsonSerializable(typeof(CanonicalContracts.LightDevice))]
[JsonSerializable(typeof(CanonicalContracts.OutletDevice))]
[JsonSerializable(typeof(CanonicalContracts.SensorDevice))]
[JsonSerializable(typeof(CanonicalContracts.ClimateDevice))]
[JsonSerializable(typeof(CanonicalContracts.CoverDevice))]
[JsonSerializable(typeof(CanonicalContracts.LockDevice))]
[JsonSerializable(typeof(CanonicalContracts.FanDevice))]
[JsonSerializable(typeof(CanonicalContracts.SmokeCoDetectorDevice))]
[JsonSerializable(typeof(CanonicalContracts.GasDetectorDevice))]
[JsonSerializable(typeof(CanonicalContracts.ValveDevice))]
[JsonSerializable(typeof(CanonicalContracts.CoordinatorDevice))]
[JsonSerializable(typeof(CanonicalContracts.SirenDevice))]
[JsonSerializable(typeof(CanonicalContracts.HumidifierDevice))]
[JsonSerializable(typeof(CanonicalContracts.WaterHeaterDevice))]
[JsonSerializable(typeof(CanonicalContracts.VacuumDevice))]
[JsonSerializable(typeof(CanonicalContracts.MediaPlayerDevice))]
[JsonSerializable(typeof(CanonicalContracts.AlarmControlPanelDevice))]
[JsonSerializable(typeof(CanonicalContracts.CameraDevice))]
[JsonSerializable(typeof(CanonicalContracts.SceneControllerDevice))]
[JsonSerializable(typeof(CanonicalContracts.ChimeDevice))]
[JsonSerializable(typeof(CanonicalContracts.ApplianceDevice))]
[JsonSerializable(typeof(CanonicalContracts.AirPurifierDevice))]
[JsonSerializable(typeof(CanonicalContracts.EvChargerDevice))]
internal sealed partial class CanonicalWireJsonContext : JsonSerializerContext;

internal readonly record struct CanonicalDeviceDiscriminator(CanonicalContracts.DeviceType Type);
