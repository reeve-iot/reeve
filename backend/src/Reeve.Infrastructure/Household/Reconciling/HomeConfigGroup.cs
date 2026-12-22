using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Household.Reconciling;

public static class HomeConfigGroup
{
    internal static readonly HomeConfig Unset = new(string.Empty, null, null, 100, "Etc/UTC", null, null);

    public static IServiceCollection AddHomeConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<HomeConfig, HomeConfig>(
            ConfigGroup.Home, (read, ct) => LoadAsync(read.Db, ct), (home, _) => home);

    internal static async Task<HomeConfig> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        await db.Homes.AsNoTracking()
            .Where(home => home.Id == SeedIds.HomeId)
            .Select(home => new HomeConfig(
                home.Name, home.Latitude, home.Longitude, home.RadiusMeters, home.TimeZoneId, home.Locale, home.Currency))
            .SingleOrDefaultAsync(cancellationToken) ?? Unset;
}
