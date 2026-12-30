using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workloads;

public sealed partial class WorkloadTokenRetentionStep(
    ReeveDbContext dbContext,
    TimeProvider time,
    ILogger<WorkloadTokenRetentionStep> logger) : IMaintenanceStep
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var cutoffDate = time.GetUtcNow() - Retention;
        var deletedCount = await dbContext.WorkloadTokens
            .Where(t => t.RevokedAtUtc < cutoffDate || t.ExpiresAtUtc < cutoffDate)
            .ExecuteDeleteAsync(stop).ConfigureAwait(false);
        if (deletedCount > 0)
        {
            LogOldTokensDeleted(logger, deletedCount, cutoffDate);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} old workload tokens (stopped working before {CutoffDate})")]
    private static partial void LogOldTokensDeleted(ILogger logger, int count, DateTimeOffset cutoffDate);
}
