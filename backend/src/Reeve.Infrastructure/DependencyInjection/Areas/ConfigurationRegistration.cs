using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Workloads.ManagedState;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterConfigurationSnapshots(IServiceCollection services)
    {
        services.AddConfigurationCore();
        services.AddChangeWatch();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAsyncStartupValidator, ChangeCatalogueStartupValidator>());
        services.AddConfigurationGroups();
        services.AddManagedConfigurationReporting();
        services.AddWorkloadManagedState();
    }

    private static void RegisterIntegrationSettings(IServiceCollection services)
    {
        services.AddScoped<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator,
            Reeve.Infrastructure.Integrations.EfInstanceConfigWriteCoordinator>();
        services.AddScoped<IntegrationSettingsStore>();
        services.AddScoped<IIntegrationSettingsStore, ResolvedIntegrationSettingsStore>();
        services.AddScoped<IInstanceConfigReader>(sp => sp.GetRequiredService<IntegrationSettingsStore>());
        services.AddScoped<IInstanceConfigWriter>(sp => sp.GetRequiredService<IntegrationSettingsStore>());
    }

    private static void RegisterRuntimeSettings(IServiceCollection services)
    {
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
    }
}
