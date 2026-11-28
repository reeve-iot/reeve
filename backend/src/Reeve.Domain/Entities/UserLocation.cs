using Reeve.Contracts;

namespace Reeve.Domain.Entities;

public sealed class UserLocation
{
    private UserLocation()
    {
    }

    public UserLocation(
        Guid id,
        Guid userId,
        double latitude,
        double longitude,
        double? altitude,
        double? accuracy,
        double? speed,
        double? heading,
        DateTimeOffset recordedAtUtc,
        DeviceKind deviceKind = DeviceKind.Phone,
        string? reporterLabel = null)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        Latitude = latitude;
        Longitude = longitude;
        Altitude = altitude;
        Accuracy = accuracy;
        Speed = speed;
        Heading = heading;
        RecordedAtUtc = recordedAtUtc;
        DeviceKind = deviceKind;
        ReporterLabel = reporterLabel;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public double Latitude { get; private set; }

    public double Longitude { get; private set; }

    public double? Altitude { get; private set; }

    public double? Accuracy { get; private set; }

    public double? Speed { get; private set; }

    public double? Heading { get; private set; }

    public DateTimeOffset RecordedAtUtc { get; private set; }

    public DeviceKind DeviceKind { get; private set; }

    public string? ReporterLabel { get; private set; }
}
