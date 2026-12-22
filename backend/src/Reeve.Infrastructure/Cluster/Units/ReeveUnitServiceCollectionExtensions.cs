using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Cluster;
using ReeveOwnedUnit = Reeve.Application.Abstractions.IOwnedUnit;

namespace Reeve.Infrastructure.Cluster.Units;

public sealed record ReeveUnitKind(string Kind, Type Unit);

public static class ReeveUnitServiceCollectionExtensions
{
    public static IServiceCollection AddReeveUnit<TUnit>(this IServiceCollection services, string kind)
        where TUnit : class, ReeveOwnedUnit
    {
        services.TryAddSingleton<TUnit>();
        return services.AddUnitKind<ReeveUnit<TUnit>>(kind, typeof(TUnit));
    }

    public static IServiceCollection AddReeveTenureUnit<TUnit>(this IServiceCollection services, string kind)
        where TUnit : class, IOwnedUnit
    {
        return services.AddUnitKind<TUnit>(kind, typeof(TUnit));
    }

    public static IServiceCollection AddReeveJob<TJob>(
        this IServiceCollection services, string kind, EligibilityFilter? eligibility = null)
        where TJob : class, IOwnedJob
    {
        services.TryAddSingleton<TJob>();
        return services.AddUnitKind<JobUnit<TJob>>(kind, typeof(TJob), eligibility);
    }

    private static IServiceCollection AddUnitKind<THost>(
        this IServiceCollection services, string kind, Type unit, EligibilityFilter? eligibility = null)
        where THost : class, IOwnedUnit
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new ReeveUnitKind(kind, unit));
        return services.AddClusterUnit<THost>(kind, options =>
        {
            options.Policy = AdoptionPolicy.Placer;
            options.Convergent = false;
            options.StartTime = TimeSpan.Zero;
            options.Eligibility = eligibility ?? EligibilityFilter.Any;
        });
    }
}
