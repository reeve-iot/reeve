using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orleans.Hosting;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.BackendCluster;

public static class BackendSiloServiceCollectionExtensions
{
    public static IServiceCollection AddBackendCluster(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => new BackendSiloName(
            sp.GetRequiredService<IAppVersionProvider>().InformationalVersion,
            ReplicaIdResolver.Require(sp.GetRequiredService<IConfiguration>())));
        services.TryAddSingleton<BackendClusterGate>();
        services.TryAddSingleton<IBackendCluster>(sp => sp.GetRequiredService<BackendClusterGate>());
        services.TryAddSingleton<BackendReplicas>();
        services.AddBackendSiloService<BackendReplicas>();
        services.TryAddSingleton<IBackendReplicas>(sp => sp.GetRequiredService<BackendReplicas>());
        services.AddBackendSiloService<IBackendReplicas>();
        services.TryAddSingleton<ReplicaLink>();
        services.AddBackendSiloService<ReplicaLink>();
        services.TryAddSingleton<ReplicaRequestHandlers>();
        services.AddBackendSiloService<ReplicaRequestHandlers>();
        return services;
    }

    public static IServiceCollection AddBackendSilo(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddBackendCluster();
        services.AddOptions<BackendClusterOptions>()
            .Bind(configuration.GetSection(BackendClusterOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BackendClusterOptions>, BackendClusterOptionsValidator>());
        services.AddSingleton<BackendSiloLauncher>();
        services.AddSingleton<IHostedService, BackendSiloHost>();
        return services;
    }

    internal static IServiceCollection AddBackendSiloExtension(this IServiceCollection services, Action<ISiloBuilder> apply) =>
        services.AddSingleton(new BackendSiloExtension(apply));

    public static IServiceCollection AddBackendSiloService<TService>(this IServiceCollection services)
        where TService : class
    {
        var descriptor = services.LastOrDefault(registered => registered.ServiceType == typeof(TService))
            ?? throw new InvalidOperationException(
                $"{typeof(TService).Name} is not registered: register it before forwarding it to the backend silo.");
        if (descriptor.Lifetime != ServiceLifetime.Singleton)
        {
            throw new InvalidOperationException(
                $"{typeof(TService).Name} is not a singleton: only singletons are forwarded to the backend silo. "
                + "A grain reaches a scoped service through IApplicationScopes.");
        }

        services.AddSingleton(new BackendSiloForward(typeof(TService)));
        return services;
    }
}
