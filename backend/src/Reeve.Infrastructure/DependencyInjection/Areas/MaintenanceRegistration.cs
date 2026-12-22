using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Maintenance.Registration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterMaintenanceSteps(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<MaintenanceStepAlert>();
        services.AddHomeSingleton<IMaintenanceGrain>();
        services
            .AddDeviceSteps(configuration)
            .AddHousekeepingSteps(configuration)
            .AddCatalogueSteps(configuration)
            .AddSecretSteps(configuration)
            .AddDiscoverySteps(configuration)
            .AddStorageSteps(configuration);
    }

    private static void RegisterRetentionOptions(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<AuditOptions>()
            .Bind(configuration.GetSection(AuditOptions.SectionName))
            .ValidateAnnotations<AuditOptions, AuditOptionsAnnotationsValidator>(AuditOptions.SectionName)
            .ValidateOnStart();

        services
            .AddOptions<EgressLogOptions>()
            .Bind(configuration.GetSection(EgressLogOptions.SectionName))
            .ValidateAnnotations<EgressLogOptions, EgressLogOptionsAnnotationsValidator>(EgressLogOptions.SectionName)
            .Validate(
                o => o.FlushWindow > TimeSpan.Zero && o.FlushWindow <= TimeSpan.FromMinutes(5),
                "EgressLog:FlushWindow must be greater than zero and at most 5 minutes.")
            .ValidateOnStart();

        services
            .AddOptions<AnalyticsOptions>()
            .Bind(configuration.GetSection(AnalyticsOptions.SectionName))
            .ValidateAnnotations<AnalyticsOptions, AnalyticsOptionsAnnotationsValidator>(AnalyticsOptions.SectionName)
            .ValidateOnStart();
    }

    private static void RegisterAuditAndEgressLog(IServiceCollection services)
    {
        services.AddScoped<AuditWriter>();
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditWriter>());
        services.AddScoped<IAuditWriteConfirmation>(sp => sp.GetRequiredService<AuditWriter>());
        services.AddSingleton<IPluginAuditSink, HostEndpointAuditSink>();
        services.AddHostedService<AuditRetentionHostedService>();

        services.AddSingleton<Reeve.Infrastructure.Security.BlockedEgressRecorder>();
        services.AddSingleton<Reeve.Infrastructure.Security.IBlockedEgressRecorder>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Security.BlockedEgressRecorder>());
        services.AddHostedService<Reeve.Infrastructure.Security.BlockedEgressWriter>();
        services.AddHostedService<Reeve.Infrastructure.Security.BlockedEgressRetentionHostedService>();
    }
}
