namespace Reeve.Mobile.Core.Abstractions;

public interface IGeolocationService
{
    Task<LocationInfo?> GetCurrentLocationAsync(CancellationToken cancellationToken = default);
}

public record LocationInfo(
    double Latitude,
    double Longitude,
    double? Altitude = null,
    double? Accuracy = null,
    double? Speed = null,
    double? Heading = null);
