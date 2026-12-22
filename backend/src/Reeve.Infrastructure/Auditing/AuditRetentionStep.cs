using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Auditing;

public sealed partial class AuditRetentionStep(
    ReeveDbContext dbContext,
    IOptions<AuditOptions> options,
    TimeProvider time,
    ILogger<AuditRetentionStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var cutoffDate = time.GetUtcNow().AddDays(-options.Value.RetentionDays);
        var deletedCount = await dbContext.AuditEntries
            .Where(e => e.CreatedAtUtc < cutoffDate)
            .ExecuteDeleteAsync(stop).ConfigureAwait(false);
        if (deletedCount > 0)
        {
            LogOldEntriesDeleted(logger, deletedCount, cutoffDate);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} old audit entries (before {CutoffDate})")]
    private static partial void LogOldEntriesDeleted(ILogger logger, int count, DateTimeOffset cutoffDate);
}
