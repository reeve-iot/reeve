namespace Reeve.Infrastructure.Geofences.Reconciling;

public sealed record GeofenceState(IReadOnlyList<GeofenceArea> Areas);

public sealed record GeofenceArea(
    Guid Id,
    double Latitude,
    double Longitude,
    double RadiusMeters,
    double MinLatitude,
    double MaxLatitude,
    double MinLongitude,
    double MaxLongitude)
{
    public bool BoxHolds(double latitude, double longitude) =>
        MinLatitude <= latitude && MaxLatitude >= latitude && MinLongitude <= longitude && MaxLongitude >= longitude;
}
