using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Geofences;

internal sealed class StoredGeofences(ReeveDbContext db) : IConfigView<GeofenceState>
{
    public GeofenceState TryGet() => new(
        [.. db.Geofences.AsNoTracking().Select(geofence => new GeofenceArea(
            geofence.Id, geofence.Latitude, geofence.Longitude, geofence.RadiusMeters,
            geofence.MinLatitude, geofence.MaxLatitude, geofence.MinLongitude, geofence.MaxLongitude))]);
}
