using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Generations;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;

namespace Reeve.Infrastructure.Workloads.Managed;

public static class ManagedWorkloadServiceCollectionExtensions
{
    public static IServiceCollection AddManagedWorkloadSettings(this IServiceCollection services, IConfiguration configuration)
    {
        var providersManaged = ManagedSections.IsPresent(configuration, WorkloadProvidersDescriptor.SectionName);
        var orchestratorManaged = ManagedSections.IsPresent(configuration, WorkloadOrchestratorDescriptor.SectionName);

        services.AddSingleton<DatabaseWorkloadSettingsSource>();
        services.AddSingleton<IWorkloadSettingsRefresh>(sp => sp.GetRequiredService<DatabaseWorkloadSettingsSource>());
        services.AddSingleton(sp => new ManagedWorkloadSettingsSource(
            sp.GetRequiredService<DatabaseWorkloadSettingsSource>(),
            () => sp.GetRequiredService<IConfigView<AppliedSnapshotState>>(),
            sp.GetRequiredService<IAppliedSnapshotActiveReader>(),
            sp.GetRequiredService<AppliedSnapshotUnmanageProgress>(),
            providersManaged,
            orchestratorManaged));
        services.AddSingleton<IManagedWorkloadSettings>(sp => sp.GetRequiredService<ManagedWorkloadSettingsSource>());
        services.AddSingleton<IWorkloadGatewaySettingsReader>(sp => new WorkloadGatewaySettingsReader(sp.GetRequiredService<ManagedWorkloadSettingsSource>()));

        services.AddSingleton(sp => new ManagedWorkloadJudgement(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ManagedWorkloadSettingsSource>(),
            sp.GetRequiredService<IOwnershipCoordinationMode>()));
        services.TryAddSingleton(ManagedWorkloadEffectsWait.Default);
        services.AddSingleton<ManagedWorkloadActivationEffects>();
        services.AddSingleton<IWorkloadRowsSeedSessions, EfWorkloadRowsSeedSessions>();
        services.AddSingleton<ManagedWorkloadRowsSeeder>();
        services.AddSingleton<IAppliedSnapshotBehaviour<DeclaredWorkloadProviders>, WorkloadProvidersBehaviour>();
        services.AddSingleton<IAppliedSnapshotBehaviour<DeclaredWorkloadOrchestrator>, WorkloadOrchestratorBehaviour>();

        services.AddAppliedSnapshotFeature(
            configuration, new WorkloadProvidersDescriptor(configuration), WorkloadProvidersDescriptor.Bind, _ => () => null,
            sp => (declared, db, cancellationToken) => sp.GetRequiredService<ManagedWorkloadRowsSeeder>().SeedProvidersAsync(declared, db, cancellationToken));
        services.AddAppliedSnapshotFeature(
            configuration, new WorkloadOrchestratorDescriptor(), WorkloadOrchestratorDescriptor.Bind, _ => () => null,
            sp => (declared, db, cancellationToken) => sp.GetRequiredService<ManagedWorkloadRowsSeeder>().SeedSelectionAsync(declared, db, cancellationToken));

        services.AddSingleton<IFeatureConfig<WorkloadProvidersConfig>>(sp => new WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, sp.GetRequiredService<ManagedWorkloadSettingsSource>(), providersManaged,
            WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>.Providers));
        services.AddSingleton<IFeatureConfig<WorkloadOrchestratorConfig>>(sp => new WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>(
            FeatureKeys.WorkloadOrchestrator, sp.GetRequiredService<ManagedWorkloadSettingsSource>(), orchestratorManaged,
            WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>.Orchestrator));

        if (providersManaged && !string.IsNullOrWhiteSpace(configuration[$"{WorkloadStorageClassSeedOptions.SectionName}:{nameof(WorkloadStorageClassSeedOptions.DefaultStorageClassName)}"]))
            services.AddSingleton<IHostedService, IgnoredStorageClassSettingReporter>();
        return services;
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
