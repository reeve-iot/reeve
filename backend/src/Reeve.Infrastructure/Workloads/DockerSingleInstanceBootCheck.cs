using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads;

public static class DockerSingleInstanceBootCheck
{
    private static readonly string[] WorkloadFeatures = [FeatureKeys.WorkloadProviders, FeatureKeys.WorkloadOrchestrator];

    public static async Task EnforceAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (!services.GetRequiredService<IOwnershipCoordinationMode>().IsClustered)
        {
            return;
        }

        var active = await services.GetRequiredService<IAppliedSnapshotActiveReader>().ReadAsync(WorkloadFeatures, cancellationToken);
        using var scope = services.CreateScope();
        var provider = await ActiveProviderAsync(
            services.GetRequiredService<IManagedWorkloadSettings>(), scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsService>(),
            active, cancellationToken);
        var instances = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .ListAllAsync(cancellationToken);

        var refusal = DockerSingleInstanceRule.Evaluate(clustered: true, provider, instances);
        if (refusal is not null)
        {
            throw new InvalidOperationException(refusal.Message);
        }
    }

    private static async Task<WorkloadProviderId?> ActiveProviderAsync(
        IManagedWorkloadSettings managed, IWorkloadOrchestratorSettingsService settings, AppliedSnapshotState active, CancellationToken cancellationToken)
    {
        using (managed.ServeActiveSnapshots(active))
        {
            try
            {
                return (await settings.GetAsync(cancellationToken)).EffectiveProvider;
            }
            catch (ManagedWorkloadSettingsNotServedException)
            {
                return null;
            }
        }
    }
}
