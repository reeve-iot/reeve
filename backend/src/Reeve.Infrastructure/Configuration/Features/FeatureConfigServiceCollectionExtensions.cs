using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Configuration.Features;

public static class FeatureConfigServiceCollectionExtensions
{
    public static IServiceCollection AddFeatureConfig<TConfig>(this IServiceCollection services, string feature)
        where TConfig : class
    {
        services.AddSingleton<IFeatureConfig<TConfig>>(sp =>
            new DatabaseFeatureConfig<TConfig>(feature, () => sp.GetRequiredService<IConfigView<TConfig>>()));
        return services;
    }

    public static IServiceCollection AddFeatureConfig<TSection, TConfig>(
        this IServiceCollection services,
        string feature,
        IConfiguration configuration,
        ManagedFeatureBinding<TSection, TConfig> binding)
        where TSection : class, new()
        where TConfig : class
    {
        if (!services.AddManagedSection(configuration, feature, binding.Section))
            return services.AddFeatureConfig<TConfig>(feature);

        return services.AddManagedFeatureConfig(feature, configuration, binding);
    }

    public static IServiceCollection AddTableBackedFeatureConfig<TConfig>(this IServiceCollection services, string feature)
        where TConfig : class
    {
        services.AddSingleton<IFeatureConfig<TConfig>>(_ => new TableBackedFeatureConfig<TConfig>(feature));
        return services;
    }

    internal static IServiceCollection AddManagedFeatureConfig<TSection, TConfig>(
        this IServiceCollection services,
        string feature,
        IConfiguration configuration,
        ManagedFeatureBinding<TSection, TConfig> binding)
        where TSection : class, new()
        where TConfig : class
    {
        services.AddManagedFeatureServices(configuration);
        services.AddSingleton(new ManagedFeatureKey(feature, binding.Section));
        services.AddSingleton(sp => new ManagedFeatureConfig<TSection, TConfig>(
            feature, binding, binding.Changed(sp), binding.Applied?.Invoke(sp), configuration, sp.GetRequiredService<ManagedDirectoryState>(), sp.GetRequiredService<ManagedSecretBindings>(),
            sp.GetRequiredService<IManagedConfigurationReporter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger($"Reeve.Managed.{feature}")));
        services.AddSingleton<IFeatureConfig<TConfig>>(sp => sp.GetRequiredService<ManagedFeatureConfig<TSection, TConfig>>());
        services.AddSingleton<IManagedFeatureRuntime>(sp => sp.GetRequiredService<ManagedFeatureConfig<TSection, TConfig>>());
        return services;
    }

    internal static IServiceCollection AddManagedConfigurationReporting(this IServiceCollection services)
    {
        services.TryAddSingleton<ManagedConfigurationReporter>(sp => new ManagedConfigurationReporter(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IManagedConfigurationReporter>(sp => sp.GetRequiredService<ManagedConfigurationReporter>());
        services.TryAddSingleton<IManagedConfigurationErrors>(sp => sp.GetRequiredService<ManagedConfigurationReporter>());
        services.TryAddSingleton<IManagedFeatures>(sp => new ManagedFeatureSet(sp.GetServices<ManagedFeatureKey>().Select(key => key.Feature)));
        return services;
    }

    internal static void AddManagedFeatureServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddManagedConfigurationReporting();
        services.TryAddSingleton(ManagedDirectoryState.None);
        services.TryAddSingleton<ManagedSecretBindings>();
        services.TryAddSingleton(new ManagedConfigurationRoot(configuration));
        services.TryAddSingleton(sp => new ManagedRestartWatch(
            sp.GetServices<ManagedSectionAtBoot>(), sp.GetServices<IManagedFeatureRuntime>(), sp.GetRequiredService<ManagedConfigurationRoot>(),
            sp.GetRequiredService<ManagedDirectoryState>(), sp.GetRequiredService<ManagedConfigurationReporter>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<ManagedRestartWatch>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAsyncStartupValidator, ManagedFeaturesStartupValidator>());
    }
}
