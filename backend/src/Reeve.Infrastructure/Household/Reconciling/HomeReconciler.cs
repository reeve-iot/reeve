using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Household.Reconciling;

public sealed class HomeReconciler(ReconcileDbContextFactory contexts, HomeConfigProvider provider, IManagedFeatures managed) : IReconciler
{
    public const string Type = "home";

    internal static readonly HomeConfig Unset = new(string.Empty, null, null, 100, "Etc/UTC", null, null);

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        if (managed.Keys.Contains(FeatureKeys.Home)) return new ReconcileResult(Unset);
        using var db = contexts.Create(context);
        var config = await db.Homes.AsNoTracking()
            .Where(home => home.Id == SeedIds.HomeId)
            .Select(home => new HomeConfig(
                home.Name, home.Latitude, home.Longitude, home.RadiusMeters, home.TimeZoneId, home.Locale, home.Currency))
            .SingleOrDefaultAsync(cancellationToken);
        return ResultOf(config ?? Unset);
    }

    internal ReconcileResult ResultOf(HomeConfig state) => new(state)
    {
        Deferred = (generation, _) =>
        {
            generation.TryActivate(Type, () => provider.Install(state));
            return Task.CompletedTask;
        },
    };
}
