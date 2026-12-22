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
    private static readonly TimeSpan TimeoutThreshold = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var now = time.GetUtcNow();
        var timeoutCutoff = now - TimeoutThreshold;
        var timedOutCount = await dbContext.DeviceCommandLogs
            .Where(c => c.Status == CommandExecutionStatus.Pending && c.CreatedAtUtc < timeoutCutoff)
            .ExecuteUpdateAsync(update => update
                .SetProperty(c => c.Status, CommandExecutionStatus.TimedOut)
                .SetProperty(c => c.CompletedAtUtc, now)
                .SetProperty(c => c.FailureReason, "Command timed out due to application restart or execution failure."), stop)
            .ConfigureAwait(false);
        if (timedOutCount > 0)
        {
            LogPendingCommandsTimedOut(logger, timedOutCount);
        }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Timing out {Count} pending device commands.")]
    private static partial void LogPendingCommandsTimedOut(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} device command log entries older than {CutoffDate}.")]
    private static partial void LogCommandLogPurged(ILogger logger, int count, DateTimeOffset cutoffDate);
}
