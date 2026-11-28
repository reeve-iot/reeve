using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiGeolocationService : IGeolocationService
{
    public async Task<LocationInfo?> GetCurrentLocationAsync(CancellationToken cancellationToken = default)
    {
        var location = await Microsoft.Maui.Devices.Sensors.Geolocation.Default.GetLocationAsync(new Microsoft.Maui.Devices.Sensors.GeolocationRequest(Microsoft.Maui.Devices.Sensors.GeolocationAccuracy.Medium, TimeSpan.FromSeconds(10)), cancellationToken);
        return location != null
            ? new LocationInfo(
                location.Latitude,
                location.Longitude,
                location.Altitude,
                location.Accuracy,
                location.Speed,
                location.Course)
            : null;
    }
}
