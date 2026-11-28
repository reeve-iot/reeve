namespace Reeve.Domain.Entities;

public sealed class UserGeofenceSignal
{
    private UserGeofenceSignal()
    {
    }

    public UserGeofenceSignal(Guid userId, Guid geofenceId, bool isInside, DateTimeOffset lastEmittedAtUtc)
    {
        UserId = userId == Guid.Empty
            ? throw new ArgumentException("User id is required.", nameof(userId))
            : userId;
        GeofenceId = geofenceId == Guid.Empty
            ? throw new ArgumentException("Geofence id is required.", nameof(geofenceId))
            : geofenceId;
        IsInside = isInside;
        LastEmittedAtUtc = lastEmittedAtUtc;
    }

    public Guid UserId { get; private set; }

    public Guid GeofenceId { get; private set; }

    public bool IsInside { get; private set; }

    public DateTimeOffset LastEmittedAtUtc { get; private set; }

    public bool ShouldEmit(bool isInside) => isInside != IsInside;

    public void Record(bool isInside, DateTimeOffset atUtc)
    {
        IsInside = isInside;
        LastEmittedAtUtc = atUtc;
    }
}
