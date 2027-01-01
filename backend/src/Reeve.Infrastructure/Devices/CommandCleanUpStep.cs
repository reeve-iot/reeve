using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public sealed partial class CommandCleanUpStep(
    ReeveDbContext dbContext,
    TimeProvider time,
    ILogger<CommandCleanUpStep> logger) : IMaintenanceStep
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var now = time.GetUtcNow();
        var retentionCutoff = now - Retention;
        var deletedCount = await dbContext.DeviceCommandLogs
            .Where(c => c.CreatedAtUtc < retentionCutoff)
            .ExecuteDeleteAsync(stop)
            .ConfigureAwait(false);
        if (deletedCount > 0)
        {
            LogCommandLogPurged(logger, deletedCount, retentionCutoff);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} device command log entries older than {CutoffDate}.")]
    private static partial void LogCommandLogPurged(ILogger logger, int count, DateTimeOffset cutoffDate);
}
