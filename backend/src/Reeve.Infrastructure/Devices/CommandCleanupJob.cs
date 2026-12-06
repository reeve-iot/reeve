using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public sealed partial class CommandCleanupJob(
    IServiceScopeFactory scopeFactory,
    TimeProvider time,
    ILogger<CommandCleanupJob> logger) : IOwnedJob
{
    public const string Key = "command-cleanup";
    internal static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TimeoutThreshold = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RetentionCutoff = TimeSpan.FromDays(90);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        logger.LogInformation("Command cleanup job is starting.");
        using var timer = new PeriodicTimer(CleanupInterval, time);
        try
        {
            do
            {
                await RunCleanupAsync(stop).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var threshold = DateTimeOffset.UtcNow.Subtract(TimeoutThreshold);

            var now = DateTimeOffset.UtcNow;
            var timedOutCount = await dbContext.DeviceCommandLogs
                .Where(c => c.Status == CommandExecutionStatus.Pending && c.CreatedAtUtc < threshold)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(c => c.Status, CommandExecutionStatus.TimedOut)
                    .SetProperty(c => c.CompletedAtUtc, now)
                    .SetProperty(c => c.FailureReason, "Command timed out due to application restart or execution failure."), cancellationToken);

            if (timedOutCount > 0)
            {
                LogPendingCommandsTimedOut(logger, timedOutCount);
            }

            var retentionCutoff = DateTimeOffset.UtcNow.Subtract(RetentionCutoff);
            var deletedCount = await dbContext.DeviceCommandLogs
                .Where(c => c.CreatedAtUtc < retentionCutoff)
                .ExecuteDeleteAsync(cancellationToken);

            if (deletedCount > 0)
            {
                LogCommandLogPurged(logger, deletedCount, retentionCutoff);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "An error occurred while cleaning up pending device commands.");
        }
    }


    [LoggerMessage(Level = LogLevel.Information, Message = "Timing out {Count} pending device commands.")]
    private static partial void LogPendingCommandsTimedOut(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} device command log entries older than {CutoffDate}.")]
    private static partial void LogCommandLogPurged(ILogger logger, int count, DateTimeOffset cutoffDate);
}
