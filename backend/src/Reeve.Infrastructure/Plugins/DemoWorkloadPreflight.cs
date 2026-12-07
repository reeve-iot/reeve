using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Infrastructure.Plugins;

public interface IDemoWorkloadPreflight
{
    Task<string?> FindBlockerAsync(Guid repositoryId, string version, CancellationToken cancellationToken);
}

public sealed partial class DemoWorkloadPreflight(
    IWorkloadInstallPreviewService previewService,
    IWorkloadOrchestratorSettingsService settingsService,
    ILogger<DemoWorkloadPreflight> logger) : IDemoWorkloadPreflight
{
    private const string StorageClassMissingCheckId = "storageclass-missing";

    private const string StorageClassTopologyCheckId = "storageclass-topology";

    internal const string UnverifiableStorageClass =
        "Reeve cannot read the cluster's StorageClasses, and no default StorageClass is set in the workload settings, so "
        + "it cannot tell whether the simulator's volume will ever bind. Set the StorageClass to use in the workload "
        + "settings, or enable the chart's read-only ClusterRole (workloads.kubernetes.clusterRole.enabled) so Reeve can check.";

    internal const string UnansweredStorageClass =
        "The workload preflight did not say whether the simulator's StorageClass exists, and no default StorageClass is set "
        + "in the workload settings, so Reeve cannot tell whether its volume will ever bind. Set the StorageClass to use in "
        + "the workload settings.";

    public async Task<string?> FindBlockerAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        WorkloadOrchestratorSettingsResponse settings;
        try
        {
            settings = await settingsService.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reading the workload orchestrator settings for the demo-content preflight failed.");
            return $"The workload orchestrator settings could not be read: {ex.Message}";
        }

        var preview = await previewService.GetPreflightAsync(
                repositoryId, version, settings.EffectiveProvider, parameters: null, cancellationToken)
            .ConfigureAwait(false);
        var configuredClass = KubernetesProviderSettings.From(settings.Settings).DefaultStorageClassName;
        var blocker = Judge(preview, configuredClass);
        if (blocker is not null)
        {
            LogDemoContentWorkloadPreflightRefused(logger, version, blocker);
        }

        return blocker;
    }

    internal static string? Judge(WorkloadPreflightPreviewResponse preview, string? configuredStorageClass)
    {
        if (!preview.Ok)
        {
            return preview.Error ?? "The workload preflight could not run.";
        }

        var failing = preview.Workloads.SelectMany(w => w.Checks).Where(c => !c.Passed).ToList();
        if (failing.FirstOrDefault(c => IsSeverity(c, "error")) is { } error)
        {
            return WithFix(error);
        }

        if (string.IsNullOrWhiteSpace(configuredStorageClass)
            && preview.Workloads.Any(w => HasCheck(w, StorageClassTopologyCheckId) && !HasCheck(w, StorageClassMissingCheckId)))
        {
            return UnansweredStorageClass;
        }

        foreach (var check in failing.Where(c => string.Equals(c.Id, StorageClassMissingCheckId, StringComparison.Ordinal)))
        {
            if (IsSeverity(check, "info"))
            {
                if (string.IsNullOrWhiteSpace(configuredStorageClass))
                {
                    return UnverifiableStorageClass;
                }

                continue;
            }

            return WithFix(check);
        }

        return null;
    }

    private static bool HasCheck(WorkloadPreflightProjection workload, string id) =>
        workload.Checks.Any(c => string.Equals(c.Id, id, StringComparison.Ordinal));

    private static bool IsSeverity(WorkloadPreflightCheckDto check, string severity) =>
        string.Equals(check.Severity, severity, StringComparison.OrdinalIgnoreCase);

    private static string WithFix(WorkloadPreflightCheckDto check) =>
        string.IsNullOrWhiteSpace(check.FixSnippet) ? check.Message : $"{check.Message} {check.FixSnippet}";

    [LoggerMessage(Level = LogLevel.Information, Message = "The demo-content workload preflight refused virtual-devices {Version}: {Reason}")]
    private static partial void LogDemoContentWorkloadPreflightRefused(ILogger logger, string version, string reason);
}
