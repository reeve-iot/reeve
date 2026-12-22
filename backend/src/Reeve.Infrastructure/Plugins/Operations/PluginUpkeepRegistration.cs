using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Plugins.Operations;

internal static class PluginUpkeepRegistration
{
    public static IServiceCollection AddPluginUpkeep(this IServiceCollection services)
    {
        services.AddScoped<IInstalledSignatureRevalidator, InstalledSignatureRevalidation>();
        services.AddScoped<PluginUpkeepGrants>();
        services.AddSingleton<PluginUpkeepOperations>();
        services.AddSingleton<PluginUpkeepConsents>();
        services.AddSingleton<PluginUpkeepSignatures>();
        services.AddBackendSiloService<PluginUpkeepOperations>();
        services.AddBackendSiloService<PluginUpkeepConsents>();
        services.AddBackendSiloService<PluginUpkeepSignatures>();
        services.AddBackendSiloService<PluginPoolFollower>();
        services.AddHomeSingleton<IPluginUpkeepGrain>();
        return services;
    }
}
