using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record RoomResponse(
    Guid Id,
    string Name,
    int SortOrder,
    string? Icon,
    int DeviceCount,
    int UtilityMeterCount);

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
