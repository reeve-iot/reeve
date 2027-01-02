using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Household;

internal static class HomeLocation
{
    public static async Task<bool?> IsMissingAsync(ReeveDbContext db, IFeatureConfig<HomeConfig> config,
        CancellationToken cancellationToken) =>
        config.IsManaged
            ? config.TryGet() is { } managed ? managed.Latitude is null || managed.Longitude is null : null
            : await db.Homes.AsNoTracking().AnyAsync(home => home.Latitude == null || home.Longitude == null, cancellationToken)
                .ConfigureAwait(false);
}
