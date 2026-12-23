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
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new ReeveUnitKind(kind, typeof(TUnit)));
        return services.AddClusterUnit<ReeveUnit<TUnit>>(kind, options =>
        {
            options.Policy = AdoptionPolicy.Placer;
            options.Convergent = false;
            options.StartTime = TimeSpan.Zero;
        });
    }
}
