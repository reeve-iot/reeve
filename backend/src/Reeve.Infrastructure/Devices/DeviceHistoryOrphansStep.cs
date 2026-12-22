using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices;

public sealed partial class DeviceHistoryOrphansStep(
    IDeviceHistoryStore store,
    ILogger<DeviceHistoryOrphansStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        long deleted = 0;
        var failures = new List<Exception>();
        foreach (var orphan in await store.FindOrphansAsync(stop).ConfigureAwait(false))
        {
            try
            {
                deleted += await store.DeleteHistoryAsync(orphan, stop).ConfigureAwait(false);
            }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException($"Removed device {orphan}: {failure.Message}", failure));
            }
        }

        if (deleted > 0)
        {
            LogOrphanHistoryDeleted(logger, deleted);
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"The history of {failures.Count} removed device(s) could not be deleted.", failures);
        }

        return deleted > 0 ? new StepOutcome.MoreToDo() : new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} history rows of removed devices.")]
    private static partial void LogOrphanHistoryDeleted(ILogger logger, long count);
}
