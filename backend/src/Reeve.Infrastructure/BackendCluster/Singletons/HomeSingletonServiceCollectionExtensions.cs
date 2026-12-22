using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

public static class HomeSingletonServiceCollectionExtensions
{
    public static IServiceCollection AddHomeSingleton<TGrain>(this IServiceCollection services)
        where TGrain : IHomeSingletonGrain
    {
        services.AddSingleton(new HomeSingleton(typeof(TGrain).Name, grains => grains.GetGrain<TGrain>(0)));
        services.AddHostedService<HomeSingletonStarter>();
        return services;
    }
}
