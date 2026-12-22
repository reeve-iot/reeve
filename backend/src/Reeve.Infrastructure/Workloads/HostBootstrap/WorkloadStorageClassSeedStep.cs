using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Maintenance;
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

public sealed partial class WorkloadStorageClassSeedStep(
    IWorkloadOrchestratorSettingsWriter settings,
    IOptions<WorkloadStorageClassSeedOptions> options,
    IFeatureConfig<WorkloadProvidersConfig> providers,
    ILogger<WorkloadStorageClassSeedStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var storageClassName = options.Value.DefaultStorageClassName?.Trim();
        if (providers.IsManaged || string.IsNullOrEmpty(storageClassName))
        {
            return new StepOutcome.Done();
        }

        var seeded = await settings
            .SeedIfNeverSavedAsync(WorkloadStorageClassSeed.Initial(storageClassName), stop).ConfigureAwait(false);

        if (seeded)
        {
            LogStorageClassSeeded(logger, storageClassName);
        }

        return new StepOutcome.Done();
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
