using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Devices;

public sealed partial class DeviceHistoryOrphanSweepJob(
    IServiceScopeFactory scopeFactory,
    IDeviceHistorySweepSignal signal,
    TimeProvider time,
    ILogger<DeviceHistoryOrphanSweepJob> logger) : IOwnedJob
{
    public const string Key = "device-history-orphan-sweep";

    internal static readonly TimeSpan BootDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var peers = signal.ListenForPeers();
        try
        {
            await Task.Delay(BootDelay, time, stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                while (await RunPassAsync(context, stop).ConfigureAwait(false) > 0)
                {
                }

                await signal.WaitAsync(Interval, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    internal async Task<long> RunPassAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDeviceHistoryStore>();

            long deleted = 0;
            foreach (var orphan in await store.FindOrphansAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    context.EnsureOwner();
                    deleted += await store.DeleteHistoryAsync(orphan, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "History of removed device {LogicalDeviceId} was not deleted; the sweep skips it for now.", orphan);
                }
            }

            if (deleted > 0)
            {
                LogOrphanHistoryDeleted(logger, deleted);
            }

            return deleted;
        }
        catch (Exception ex) when (ex is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Sweeping the history of removed devices failed.");
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} history rows of removed devices.")]
    private static partial void LogOrphanHistoryDeleted(ILogger logger, long count);
}
