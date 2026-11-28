namespace Reeve.Mobile.Core.Devices;

public sealed record GeoPoint(double Lat, double Lon);

public static class MapProjection
{
    private const double EarthRadiusMetres = 6371000.0;

    public static double DistanceMetres(GeoPoint a, GeoPoint b)
    {
        var lat1 = DegreesToRadians(a.Lat);
        var lat2 = DegreesToRadians(b.Lat);
        var dLat = DegreesToRadians(b.Lat - a.Lat);
        var dLon = DegreesToRadians(b.Lon - a.Lon);

        var h = (Math.Sin(dLat / 2.0) * Math.Sin(dLat / 2.0))
                + (Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2.0) * Math.Sin(dLon / 2.0));
        var c = 2.0 * Math.Atan2(Math.Sqrt(h), Math.Sqrt(1.0 - h));
        return EarthRadiusMetres * c;
    }

    public static bool IsHome(GeoPoint person, GeoPoint home, double radiusMetres)
        => DistanceMetres(person, home) <= radiusMetres;

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;
}
