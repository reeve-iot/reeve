using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Workloads.Abstractions;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class WorkloadStorageClassSeedOptions
{
    public const string SectionName = "Workloads";

    public string? DefaultStorageClassName { get; set; }
}

public sealed partial class WorkloadStorageClassSeedJob(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkloadStorageClassSeedOptions> options,
    IFeatureConfig<WorkloadProvidersConfig> providers,
    ILogger<WorkloadStorageClassSeedJob> logger) : IOwnedJob
{
    public const string Key = "workload-storage-class-seed";

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        var storageClassName = options.Value.DefaultStorageClassName?.Trim();
        if (providers.IsManaged || string.IsNullOrEmpty(storageClassName))
        {
            return;
        }

        context.EnsureOwner();
        await using var scope = scopeFactory.CreateAsyncScope();
        var seeded = await scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsWriter>()
            .SeedIfNeverSavedAsync(WorkloadStorageClassSeed.Initial(storageClassName), stop).ConfigureAwait(false);

        if (seeded)
        {
            LogStorageClassSeeded(logger, storageClassName);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Seeded the default workload StorageClass '{StorageClass}' from configuration; the workload settings own it from now on.")]
    private static partial void LogStorageClassSeeded(ILogger logger, string storageClass);
}

internal static class WorkloadStorageClassSeed
{
    public static WorkloadOrchestratorSettings Initial(string storageClassName) =>
        WorkloadSettingsDefaults.Initial().WithProvider(
            KubernetesProvider.Id, new JsonObject { ["defaultStorageClassName"] = storageClassName });
}
