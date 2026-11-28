using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

public sealed record GeofenceResponse(
    Guid Id,
    string Name,
    double Latitude,
    double Longitude,
    double RadiusMeters,
    Guid UserId);

public sealed record CreateGeofenceRequest(
    [Required] [StringLength(200)] string Name,
    [Range(-90.0, 90.0)] double Latitude,
    [Range(-180.0, 180.0)] double Longitude,
    [Range(0.01, 100000.0)] double RadiusMeters);

public sealed record UpdateGeofenceRequest(
    [Required] [StringLength(200)] string Name,
    [Range(-90.0, 90.0)] double Latitude,
    [Range(-180.0, 180.0)] double Longitude,
    [Range(0.01, 100000.0)] double RadiusMeters);
