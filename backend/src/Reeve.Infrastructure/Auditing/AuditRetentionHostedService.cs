using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Auditing;

public sealed class AuditRetentionHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<AuditOptions> options,
    ILogger<AuditRetentionHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(24);
    private readonly IServiceScopeFactory scopeFactory = scopeFactory;
    private readonly AuditOptions options = options.Value;
    private readonly ILogger<AuditRetentionHostedService> logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Audit Retention Hosted Service is starting with retention days: {RetentionDays}", options.RetentionDays);

        await CleanupOldAuditEntriesAsync(stoppingToken);

        using var timer = new PeriodicTimer(CleanupInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CleanupOldAuditEntriesAsync(stoppingToken);
        }
    }

    private async Task CleanupOldAuditEntriesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var cutoffDate = DateTimeOffset.UtcNow.AddDays(-options.RetentionDays);

            var deletedCount = await dbContext.AuditEntries
                .Where(e => e.CreatedAtUtc < cutoffDate)
                .ExecuteDeleteAsync(cancellationToken);

            if (deletedCount > 0)
            {
                logger.LogInformation("Deleted {Count} old audit entries (before {CutoffDate})", deletedCount, cutoffDate);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while cleaning up old audit entries.");
        }
    }
}
