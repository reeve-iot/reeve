namespace Reeve.Application.Configuration;

public sealed record HomeConfig(
    string Name,
    double? Latitude,
    double? Longitude,
    double RadiusMeters,
    string TimeZoneId,
    string? Locale,
    string? Currency);
