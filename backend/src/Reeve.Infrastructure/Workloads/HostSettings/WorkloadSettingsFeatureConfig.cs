using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadSettingsFeatureConfig<TConfig>(
    string feature,
    ManagedWorkloadSettingsSource source,
    bool managed,
    Func<WorkloadOrchestratorSettings, TConfig> project) : IFeatureConfig<TConfig>
    where TConfig : class
{
    public string Feature { get; } = feature;

    public bool IsManaged => managed;

    public TConfig? TryGet() =>
        source.Loaded is { } snapshot ? project(GatewayUrlsInDocument.With(snapshot.Library, snapshot.Gateway)) : null;

    public void EnsureWritable()
    {
        if (managed) throw new FeatureManagedException(Feature);
        foreach (var held in new[] { FeatureKeys.WorkloadProviders, FeatureKeys.WorkloadOrchestrator })
        {
            if (source.HeldBySnapshot(held)) throw new FeatureManagedException(held);
        }
    }

    public static WorkloadProvidersConfig Providers(WorkloadOrchestratorSettings document) =>
        new() { Providers = document.Providers };

    public static WorkloadOrchestratorConfig Orchestrator(WorkloadOrchestratorSettings document) => new()
    {
        Provider = document.Provider,
        AllowUnpinnedImages = document.AllowUnpinnedImages,
        Mirrors = document.Mirrors,
    };
}
