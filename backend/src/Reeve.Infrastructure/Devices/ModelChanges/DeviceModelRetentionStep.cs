using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed partial class DeviceModelRetentionStep(
    IDeviceModelJobStore store,
    RetiredDevicePurger purger,
    IOptions<DeviceModelOptions> options,
    TimeProvider time,
    ILogger<DeviceModelRetentionStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var retention = options.Value.EventRetention;
        var removed = await store.DeleteExpiredAsync(retention, stop).ConfigureAwait(false);
        var retired = await purger.PurgeAsync(retention, time.GetUtcNow(), stop).ConfigureAwait(false);
        if (removed > 0 || retired > 0)
        {
            LogModelHistoryPurged(logger, removed, retired);
        }

        return removed >= EfDeviceModelJobStore.ExpiredBatchSize || retired >= RetiredDevicePurger.MaxRemovals
            ? new StepOutcome.MoreToDo()
            : new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {HistoryCount} device model history rows and {DeviceCount} retired devices.")]
    private static partial void LogModelHistoryPurged(ILogger logger, int historyCount, int deviceCount);
}
