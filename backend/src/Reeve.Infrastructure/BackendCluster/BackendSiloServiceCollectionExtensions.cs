using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orleans.Hosting;

namespace Reeve.Infrastructure.BackendCluster;

public static class BackendSiloServiceCollectionExtensions
{
    public static IServiceCollection AddBackendSilo(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BackendClusterOptions>()
            .Bind(configuration.GetSection(BackendClusterOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BackendClusterOptions>, BackendClusterOptionsValidator>());
        services.AddSingleton<BackendClusterGate>();
        services.AddSingleton<IBackendCluster>(sp => sp.GetRequiredService<BackendClusterGate>());
        services.AddSingleton<IBackendSilos, BackendSilos>();
        services.AddSingleton<BackendSiloLauncher>();
        services.AddSingleton<IHostedService, BackendSiloSupervisor>();
        return services;
    }

    internal static IServiceCollection AddBackendSiloExtension(this IServiceCollection services, Action<ISiloBuilder> extend) =>
        services.AddSingleton(new BackendSiloExtension(extend));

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
