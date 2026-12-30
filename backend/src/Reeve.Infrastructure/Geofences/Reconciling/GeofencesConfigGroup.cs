using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Geofences.Reconciling;

public static class GeofencesConfigGroup
{
    public static IServiceCollection AddGeofencesConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<List<GeofenceArea>, GeofenceState>(
            ConfigGroup.Geofences, (read, ct) => LoadAsync(read.Db, ct), (areas, _) => new GeofenceState(areas));

    internal static Task<List<GeofenceArea>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.Geofences.AsNoTracking()
            .OrderBy(geofence => geofence.Id)
            .Select(geofence => new GeofenceArea(
                geofence.Id, geofence.Latitude, geofence.Longitude, geofence.RadiusMeters,
                geofence.MinLatitude, geofence.MaxLatitude, geofence.MinLongitude, geofence.MaxLongitude))
            .ToListAsync(cancellationToken);
}
