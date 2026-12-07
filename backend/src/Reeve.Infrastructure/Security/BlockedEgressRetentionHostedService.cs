using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Security;

public sealed partial class BlockedEgressRetentionHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<EgressLogOptions> options,
    ISystemClock clock,
    ILogger<BlockedEgressRetentionHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(24);
    private readonly IServiceScopeFactory scopeFactory = scopeFactory;
    private readonly EgressLogOptions options = options.Value;
    private readonly ISystemClock clock = clock;
    private readonly ILogger<BlockedEgressRetentionHostedService> logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogBlockedEgressRetentionStarting(logger, options.RetentionDays);

        await PruneOnceAsync(stoppingToken);

        using var timer = new PeriodicTimer(CleanupInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await PruneOnceAsync(stoppingToken);
        }
    }

    internal async Task<int> PruneOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var cutoff = clock.UtcNow.AddDays(-options.RetentionDays);

            var deletedCount = await dbContext.BlockedEgressEvents
                .Where(e => e.LastSeenUtc < cutoff)
                .ExecuteDeleteAsync(cancellationToken);

            if (deletedCount > 0)
            {
                LogEventsDeleted(logger, deletedCount, cutoff);
            }

            return deletedCount;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while pruning blocked-egress events.");
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Blocked-egress retention service starting with retention days: {RetentionDays}")]
    private static partial void LogBlockedEgressRetentionStarting(ILogger logger, int retentionDays);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} blocked-egress events (LastSeenUtc before {Cutoff}).")]
    private static partial void LogEventsDeleted(ILogger logger, int count, DateTimeOffset cutoff);
}
