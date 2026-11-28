namespace Reeve.Domain.Entities;

public sealed class Geofence
{
    private const double EarthRadiusMeters = 6371e3;

    private Geofence()
    {
    }

    public Geofence(
        Guid id,
        string name,
        double latitude,
        double longitude,
        double radiusMeters,
        Guid userId)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Id is required.", nameof(id)) : id;
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("Name is required.", nameof(name)) : name;
        Latitude = (latitude < -90 || latitude > 90) ? throw new ArgumentException("Latitude must be between -90 and 90.", nameof(latitude)) : latitude;
        Longitude = (longitude < -180 || longitude > 180) ? throw new ArgumentException("Longitude must be between -180 and 180.", nameof(longitude)) : longitude;
        RadiusMeters = radiusMeters <= 0 ? throw new ArgumentException("Radius must be greater than zero.", nameof(radiusMeters)) : radiusMeters;
        UserId = userId == Guid.Empty ? throw new ArgumentException("UserId is required.", nameof(userId)) : userId;
        RecalculateBoundingBox();
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public double Latitude { get; private set; }

    public double Longitude { get; private set; }

    public double RadiusMeters { get; private set; }

    public double MinLatitude { get; private set; }

    public double MaxLatitude { get; private set; }

    public double MinLongitude { get; private set; }

    public double MaxLongitude { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public void Update(string name, double latitude, double longitude, double radiusMeters)
    {
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("Name is required.", nameof(name)) : name;
        Latitude = (latitude < -90 || latitude > 90) ? throw new ArgumentException("Latitude must be between -90 and 90.", nameof(latitude)) : latitude;
        Longitude = (longitude < -180 || longitude > 180) ? throw new ArgumentException("Longitude must be between -180 and 180.", nameof(longitude)) : longitude;
        RadiusMeters = radiusMeters <= 0 ? throw new ArgumentException("Radius must be greater than zero.", nameof(radiusMeters)) : radiusMeters;
        RecalculateBoundingBox();
    }

    private void RecalculateBoundingBox()
    {
        var latitudeDelta = RadiansToDegrees(RadiusMeters / EarthRadiusMeters);
        MinLatitude = Math.Max(-90d, Latitude - latitudeDelta);
        MaxLatitude = Math.Min(90d, Latitude + latitudeDelta);

        var cosineLatitude = Math.Cos(DegreesToRadians(Latitude));
        if (MinLatitude <= -90d || MaxLatitude >= 90d || Math.Abs(cosineLatitude) < 1e-12d)
        {
            SetGlobalLongitudeBounds();
            return;
        }

        var longitudeDelta = RadiansToDegrees(RadiusMeters / (EarthRadiusMeters * cosineLatitude));
        if (double.IsNaN(longitudeDelta) || double.IsInfinity(longitudeDelta) || longitudeDelta >= 180d)
        {
            SetGlobalLongitudeBounds();
            return;
        }

        var minLongitude = Longitude - longitudeDelta;
        var maxLongitude = Longitude + longitudeDelta;
        if (minLongitude < -180d || maxLongitude > 180d)
        {
            SetGlobalLongitudeBounds();
            return;
        }

        MinLongitude = minLongitude;
        MaxLongitude = maxLongitude;
    }

    private void SetGlobalLongitudeBounds()
    {
        MinLongitude = -180d;
        MaxLongitude = 180d;
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180d;

    private static double RadiansToDegrees(double radians) => radians * 180d / Math.PI;
}
