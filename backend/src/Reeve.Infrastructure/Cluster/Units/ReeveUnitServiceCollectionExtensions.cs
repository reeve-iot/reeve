using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Cluster;
using ReeveOwnedUnit = Reeve.Application.Abstractions.IOwnedUnit;

namespace Reeve.Infrastructure.Cluster.Units;

public sealed record ReeveUnitKind(string Kind, Type Unit, EligibilityFilter Eligibility);

public static class ReeveUnitServiceCollectionExtensions
{
    public static IServiceCollection AddReeveUnit<TUnit>(this IServiceCollection services, string kind, EligibilityFilter eligibility)
        where TUnit : class, ReeveOwnedUnit
    {
        services.TryAddSingleton<TUnit>();
        return services.AddUnitKind<ReeveUnit<TUnit>>(kind, typeof(TUnit), eligibility);
    }

    public static IServiceCollection AddReeveTenureUnit<TUnit>(this IServiceCollection services, string kind, EligibilityFilter eligibility)
        where TUnit : class, IOwnedUnit
    {
        return services.AddUnitKind<TUnit>(kind, typeof(TUnit), eligibility);
    }

    public static IServiceCollection AddReeveJob<TJob>(this IServiceCollection services, string kind, EligibilityFilter eligibility)
        where TJob : class, IOwnedJob
    {
        services.TryAddSingleton<TJob>();
        return services.AddUnitKind<JobUnit<TJob>>(kind, typeof(TJob), eligibility);
    }

    private static IServiceCollection AddUnitKind<THost>(this IServiceCollection services, string kind, Type unit, EligibilityFilter eligibility)
        where THost : class, IOwnedUnit
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        services.TryAddSingleton<HeldUnitKinds>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new ReeveUnitKind(kind, unit, eligibility));
        return services.AddClusterUnit<THost>(kind, options =>
        {
            options.Policy = AdoptionPolicy.Placer;
            options.Convergent = false;
            options.StartTime = TimeSpan.Zero;
            options.Eligibility = eligibility;
        });
    }
}
