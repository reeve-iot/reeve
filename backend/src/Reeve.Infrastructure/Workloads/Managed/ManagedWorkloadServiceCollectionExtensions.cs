using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;

namespace Reeve.Infrastructure.Workloads.Managed;

public static class ManagedWorkloadServiceCollectionExtensions
{
    public static IServiceCollection AddManagedWorkloadSettings(this IServiceCollection services, IConfiguration configuration)
    {
        var providersManaged = services.AddDeclaredFeature(configuration, FeatureKeys.WorkloadProviders, WorkloadProvidersDescriptor.SectionName);
        var orchestratorManaged = services.AddDeclaredFeature(configuration, FeatureKeys.WorkloadOrchestrator, WorkloadOrchestratorDescriptor.SectionName);

        services.AddSingleton<DatabaseWorkloadSettingsSource>();
        services.AddSingleton<IWorkloadSettingsRefresh>(sp => sp.GetRequiredService<DatabaseWorkloadSettingsSource>());
        services.AddSingleton<IManagedWorkloadSettings>(new ManagedWorkloadSettings(providersManaged, orchestratorManaged));
        services.AddSingleton<IWorkloadGatewaySettingsReader>(sp => new WorkloadGatewaySettingsReader(sp.GetRequiredService<DatabaseWorkloadSettingsSource>()));

        services.AddSingleton<ManagedWorkloadJudgement>();
        services.AddSingleton<DeclaredWorkloadSettingsReader>();
        services.AddSingleton<DeclaredWorkloadSettingsWriter>();
        services.AddBackendSiloService<DeclaredWorkloadSettingsWriter>();
        services.AddHomeSingleton<IDeclaredWorkloadSettingsGrain>();

        services.AddSingleton<IFeatureConfig<WorkloadProvidersConfig>>(sp => new WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, sp.GetRequiredService<DatabaseWorkloadSettingsSource>(), providersManaged,
            WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>.Providers));
        services.AddSingleton<IFeatureConfig<WorkloadOrchestratorConfig>>(sp => new WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>(
            FeatureKeys.WorkloadOrchestrator, sp.GetRequiredService<DatabaseWorkloadSettingsSource>(), orchestratorManaged,
            WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>.Orchestrator));

        if (providersManaged && !string.IsNullOrWhiteSpace(configuration[$"{WorkloadStorageClassSeedOptions.SectionName}:{nameof(WorkloadStorageClassSeedOptions.DefaultStorageClassName)}"]))
            services.AddSingleton<IHostedService, IgnoredStorageClassSettingReporter>();
        return services;
    }

    private static bool AddDeclaredFeature(this IServiceCollection services, IConfiguration configuration, string feature, string section)
    {
        if (!services.AddManagedSection(configuration, feature, section)) return false;
        services.AddSingleton(new ManagedFeatureKey(feature, section));
        services.AddSingleton<IManagedFeatureRuntime>(new DeclaredWorkloadFeature(feature));
        return true;
    }
}

internal sealed class DeclaredWorkloadFeature(string feature) : IManagedFeatureRuntime
{
    public string Feature => feature;

    public void Start()
    {
    }
}

internal sealed class IgnoredStorageClassSettingReporter(IManagedConfigurationReporter reporter) : IHostedService
{
    public const string Setting = $"{WorkloadStorageClassSeedOptions.SectionName}:{nameof(WorkloadStorageClassSeedOptions.DefaultStorageClassName)}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        reporter.Invalid(
            Setting,
            $"{Setting} is ignored while {ManagedSections.PathOf(WorkloadProvidersDescriptor.SectionName)} is declared; set Kubernetes:DefaultStorageClassName there");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
