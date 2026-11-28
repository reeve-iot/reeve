using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record CategoryResponse(
    Guid Id,
    string Key,
    string Name,
    int SortOrder,
    bool IsSystem,
    int DeviceCount);

public sealed record RoomResponse(
    Guid Id,
    string Name,
    int SortOrder,
    string? Icon,
    int DeviceCount,
    int UtilityMeterCount);

public sealed record CreateRoomRequest([Required] [StringLength(200)] [NoControlCharacters] string Name, int SortOrder, [StringLength(64)] [NoControlCharacters] string? Icon);

public sealed record UpdateRoomRequest([Required] [StringLength(200)] [NoControlCharacters] string Name, int SortOrder, [StringLength(64)] [NoControlCharacters] string? Icon);

public sealed record UpdateDeviceAssignmentRequest(Guid? RoomId);

public sealed record DeviceAssignmentResponse(Guid DeviceId, Guid? RoomId, DateTimeOffset UpdatedAtUtc);

public sealed record UpdateDeviceMetadataRequest([Required] [StringLength(200)] [NoControlCharacters] string FriendlyName, IReadOnlyDictionary<string, string?>? CapabilityFriendlyNames = null, IReadOnlyDictionary<string, bool>? CriticalCapabilities = null)
{
    /// <summary>Per-device fresh/stale window in seconds. Null leaves it untouched, non-positive clears it back
    /// to the type default.</summary>
    [Range(0, 86400)]
    public int? FreshnessTtlSecondsOverride { get; init; }
}

public sealed record DeviceMetadataResponse(Guid DeviceId, string FriendlyName, IReadOnlyDictionary<string, string?> CapabilityFriendlyNames, DateTimeOffset UpdatedAtUtc, IReadOnlyCollection<string> CriticalCapabilities)
{
    /// <summary>Echoes the stored per-device freshness window (null = none), so the UI re-hydrates the field
    /// after a save exactly as it does for CriticalCapabilities.</summary>
    public int? FreshnessTtlSecondsOverride { get; init; }
}

/// <summary>The administrator's names for the areas one device reports, keyed by the area id the device reports.
/// An area with no entry shows under whatever the device calls it.</summary>
public sealed record DeviceAreaLabelsResponse(IReadOnlyDictionary<string, string> Labels);

/// <summary>Names one area of a device. A null or blank <see cref="Label"/> clears the name.</summary>
public sealed record SetDeviceAreaLabelRequest(
    [Required] [StringLength(200)] [NoControlCharacters] string AreaId,
    [StringLength(200)] [NoControlCharacters] string? Label);

/// <summary>Locale (BCP-47) and Currency (ISO 4217) are nullable — absent until first onboarding completes.
/// Latitude and Longitude are both null while the home has no location.</summary>
public sealed record HomeResponse(
    Guid Id,
    string Name,
    double? Latitude,
    double? Longitude,
    double RadiusMeters,
    string TimeZoneId,
    DateTimeOffset CreatedAtUtc,
    string? Locale = null,
    string? Currency = null)
{
    /// <summary>Mirrors the <c>BabyMonitor:Enabled</c> deployment option; read-only.</summary>
    public bool BabyMonitorEnabled { get; init; }

    public bool HasLocation { get; init; }
}

public sealed record UpdateHomeLocationRequest(
    [Required] [Range(-90.0, 90.0)] double? Latitude,
    [Required] [Range(-180.0, 180.0)] double? Longitude,
    [Range(1.0, 100000.0)] double RadiusMeters);

/// <summary>Edits the household-wide home settings outside onboarding. Latitude and Longitude must both be sent:
/// both set, or both an explicit null for a home without a location. Each is ranged, which also refuses NaN.</summary>
public sealed record UpdateHomeSettingsRequest(
    [Required] [StringLength(100)] [NoControlCharacters] string TimeZoneId,
    [property: JsonRequired] [Range(-90.0, 90.0)] double? Latitude,
    [property: JsonRequired] [Range(-180.0, 180.0)] double? Longitude,
    [Range(1.0, 100000.0)] double RadiusMeters)
{
    /// <summary>A value that differs from the deployment option is refused.</summary>
    public bool? BabyMonitorEnabled { get; init; }
}
