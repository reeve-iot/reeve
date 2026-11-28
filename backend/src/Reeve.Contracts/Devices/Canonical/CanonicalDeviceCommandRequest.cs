using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>HTTP body for the canonical command path: canonical vocabulary only, never vendor wire values.
/// <see cref="DeviceType"/> and each <see cref="DeviceCommandValue.Kind"/> serialize as PascalCase member-name strings here, unlike their numeric DB storage.</summary>
public sealed record CanonicalDeviceCommandRequest(
    [property: JsonRequired] DeviceType DeviceType,
    IReadOnlyList<DeviceCommandValue> Values);
