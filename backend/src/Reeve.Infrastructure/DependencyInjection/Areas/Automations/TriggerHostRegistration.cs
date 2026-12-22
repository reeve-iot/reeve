using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class TriggerHostRegistration
{
    public static IServiceCollection AddTriggerRuns(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<TriggerRunOptions>()
            .Bind(configuration.GetSection(TriggerRunOptions.SectionName))
            .ValidateAnnotations<TriggerRunOptions, TriggerRunOptionsAnnotationsValidator>(TriggerRunOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<TriggerRunDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<TriggerRunDispatcher>());
        return services;
    }

    public static IServiceCollection AddTriggerHost(this IServiceCollection services)
    {
        services.AddSingleton<ITriggerPluginRegistration, BuiltInAutomationPlugins>();
        services.AddSingleton<TriggerPluginRegistry>(sp =>
        {
            var diRegistrations = sp.GetServices<ITriggerPluginRegistration>();
            var factories = sp.GetServices<ITriggerPluginFactory>();
            return new TriggerPluginRegistry(factories, diRegistrations);
        });
        services.AddSingleton(sp => new HolderWindowClaim(
            new Lazy<IConnectionMultiplexer>(() => sp.GetRequiredService<IConnectionMultiplexer>()),
            sp.GetRequiredService<DomainMetrics>(),
            sp.GetRequiredService<ILogger<HolderWindowClaim>>()));
        services.AddSingleton<ICooldownGate>(sp => new ClusterCooldownGate(sp.GetRequiredService<WindowClaim>()));
        services.AddSingleton(sp => new Lazy<ICooldownGate>(() => sp.GetRequiredService<ICooldownGate>()));
        services.AddSingleton<InfrastructureUserLocationFeed>();
        services.AddSingleton<IUserLocationFeed>(sp => sp.GetRequiredService<InfrastructureUserLocationFeed>());
        services.AddSingleton(sp => new Lazy<IUserLocationFeed>(() => sp.GetRequiredService<IUserLocationFeed>()));
        services.AddSingleton<AutomationTriggerReloader>();
        services.AddSingleton<IAutomationTriggerReloader>(sp => sp.GetRequiredService<AutomationTriggerReloader>());
        services.AddKeyedSingleton<TimeProvider>("trigger-start", TimeProvider.System);
        services.AddSingleton<ITriggerSyncSource, GenerationTriggerSyncSource>();
        services.AddSingleton<TriggerSyncRunner>();
        services.AddReeveUnit<TriggerHostOwnedUnit>(TriggerHostOwnedUnit.Key, SafeModeCapability.NotInSafeMode);
        services.AddHostedService<FeedDrivenTriggerHostedService>();
        return services;
    }
}
