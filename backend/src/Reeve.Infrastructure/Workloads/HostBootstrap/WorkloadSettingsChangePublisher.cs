using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

internal static class WorkloadSettingsChangePublisher
{
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(5);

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
