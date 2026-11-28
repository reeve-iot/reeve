using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>A scene controller / button remote: no controllable state, only momentary events via
/// <c>deviceEventOccurred</c>.</summary>
public sealed record SceneControllerDevice(
    Guid Id,
    string SourceId,
    string FriendlyName,
    bool Online,
    DateTimeOffset? LastUpdateUtc,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<ButtonChannel>? Buttons = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.SceneController, Online, LastUpdateUtc, UnmappedProperties);
