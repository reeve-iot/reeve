using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

internal static class WorkloadSettingsChangePublisher
{
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(5);

    internal static Task PublishAsync(IWorkloadSettingsRefresh refresh, IWorkloadOrchestratorSettingsChanges changes, ILogger logger) =>
        PublishAsync(
            async token =>
            {
                await refresh.RefreshAsync(token).ConfigureAwait(false);
                await changes.ChangedAsync(token).ConfigureAwait(false);
            },
            logger,
            "Publishing the workload settings change failed; the next refresh or change entry brings every replica current.",
            TimeProvider.System);

    internal static async Task PublishAsync(
        Func<CancellationToken, Task> publish, ILogger logger, string warning, TimeProvider timeProvider)
    {
        try
        {
            using var timeout = new CancellationTokenSource(PublishTimeout, timeProvider);
            await publish(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "{Warning}", warning);
        }
    }
}
