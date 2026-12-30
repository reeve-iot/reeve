using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Discovery;

internal sealed partial class DiscoveryCleanUpStep(
    ReeveDbContext dbContext,
    IOptions<DiscoveryOptions> options,
    TimeProvider time,
    ILogger<DiscoveryCleanUpStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        await RemoveStaleInventoryAsync(time.GetUtcNow(), stop).ConfigureAwait(false);
        return new StepOutcome.Done();
    }

    private async Task RemoveStaleInventoryAsync(DateTimeOffset now, CancellationToken stop)
    {
        var ttlMinutes = Math.Max(1, options.Value.InventoryTtlMinutes);
        var staleBefore = now - TimeSpan.FromMinutes(ttlMinutes);
        var deleted = await dbContext.NodeHardwareInventoryItems
            .Where(e => e.LastSeenUtc < staleBefore)
            .ExecuteDeleteAsync(stop).ConfigureAwait(false);
        if (deleted > 0)
        {
            LogInventoryDeleted(logger, deleted, ttlMinutes);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} node hardware inventory rows not seen for {Ttl} minutes.")]
    private static partial void LogInventoryDeleted(ILogger logger, int count, int ttl);
}
