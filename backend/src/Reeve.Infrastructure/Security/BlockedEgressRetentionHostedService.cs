using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Security;

public sealed class BlockedEgressRetentionHostedService(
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
        logger.LogInformation(
            "Blocked-egress retention service starting with retention days: {RetentionDays}", options.RetentionDays);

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
                logger.LogInformation(
                    "Deleted {Count} blocked-egress events (LastSeenUtc before {Cutoff}).", deletedCount, cutoff);
            }

            return deletedCount;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while pruning blocked-egress events.");
            return 0;
        }
    }
}
