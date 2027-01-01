using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Plugins.Operations;

internal static class PluginUpkeepRegistration
{
    public static IServiceCollection AddPluginUpkeep(this IServiceCollection services)
    {
        services.AddScoped<IInstalledSignatureRevalidator, InstalledSignatureRevalidation>();
        services.AddScoped(provider => new PluginConsentRefresh(
            provider.GetService<IWorkloadConsentEnforcer>(),
            provider.GetRequiredService<IClusterBus>(),
            provider.GetRequiredService<ILogger<PluginConsentRefresh>>()));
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
