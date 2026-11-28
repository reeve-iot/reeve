using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Generations;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

public static class GenerationServiceCollectionExtensions
{
    public static IServiceCollection AddGenerationReaders(this IServiceCollection services)
    {
        services.TryAddSingleton<IConfigActionRunner, ConfigActionRunner>();
        return services;
    }

    public static IServiceCollection AddConfigView<TState>(this IServiceCollection services, string aggregateType)
        where TState : class
    {
        services.AddSingleton<IConfigView<TState>>(sp => new ConfigView<TState>(sp.GetRequiredService<IClusterScopeAccessor>(), sp.GetRequiredService<IClusterGenerations>(), aggregateType));
        return services;
    }
}
