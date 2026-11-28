using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class GpsPollingPolicy
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan ThrottledInterval = TimeSpan.FromMinutes(5);

    public const double LowBatteryThreshold = 0.20;

    public const double StationaryRadiusMeters = 50;

    public TimeSpan NormalInterval { get; set; } = DefaultInterval;

    public TimeSpan ComputeDelay(double batteryLevel, bool isCharging, LocationInfo? lastKnownLocation, LocationInfo? previousLocation = null)
    {
        var isLowBattery = batteryLevel >= 0 && batteryLevel < LowBatteryThreshold && !isCharging;
        if (isLowBattery)
        {
            return ThrottledInterval;
        }

        if (lastKnownLocation is not null)
        {
            var speed = lastKnownLocation.Speed;
            if (speed is not null)
            {
                return speed <= 0 ? ThrottledInterval : NormalInterval;
            }

            if (previousLocation is not null)
            {
                var noiseFloor = Math.Max(
                    StationaryRadiusMeters,
                    Math.Max(previousLocation.Accuracy ?? 0, lastKnownLocation.Accuracy ?? 0));

                return DistanceMeters(previousLocation, lastKnownLocation) > noiseFloor
                    ? NormalInterval
                    : ThrottledInterval;
            }
        }

        return NormalInterval;
    }

    private static double DistanceMeters(LocationInfo from, LocationInfo to)
    {
        const double earthRadiusMeters = 6_371_000;

        var lat1 = double.DegreesToRadians(from.Latitude);
        var lat2 = double.DegreesToRadians(to.Latitude);
        var deltaLat = lat2 - lat1;
        var deltaLon = double.DegreesToRadians(to.Longitude - from.Longitude);

        var a = (Math.Sin(deltaLat / 2) * Math.Sin(deltaLat / 2))
            + (Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(deltaLon / 2) * Math.Sin(deltaLon / 2));

        return 2 * earthRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }
}
