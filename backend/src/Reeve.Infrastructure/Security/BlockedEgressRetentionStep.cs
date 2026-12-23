using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Security;

public sealed partial class BlockedEgressRetentionStep(
    ReeveDbContext dbContext,
    IOptions<EgressLogOptions> options,
    TimeProvider time,
    ILogger<BlockedEgressRetentionStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var cutoff = time.GetUtcNow().AddDays(-options.Value.RetentionDays);
        var deletedCount = await dbContext.BlockedEgressEvents
            .Where(e => e.LastSeenUtc < cutoff)
            .ExecuteDeleteAsync(stop).ConfigureAwait(false);
        if (deletedCount > 0)
        {
            LogEventsDeleted(logger, deletedCount, cutoff);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} blocked-egress events (LastSeenUtc before {Cutoff}).")]
    private static partial void LogEventsDeleted(ILogger logger, int count, DateTimeOffset cutoff);
}
