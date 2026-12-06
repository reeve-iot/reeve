using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class DemoModeContentHostedService(
    IServiceScopeFactory scopeFactory,
    IBootLockProvider bootLocks,
    IOptions<DemoModeOptions> demoModeOptions,
    ILogger<DemoModeContentHostedService> logger) : BackgroundService
{
    private const int MaxAttempts = 12;
    private const string LeaderLockKey = "DemoContentSeed_Leader";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!demoModeOptions.Value.Enabled)
        {
            return;
        }

        for (var attempt = 1; attempt <= MaxAttempts && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await using var leaderLock = await bootLocks.TryAcquireAsync(LeaderLockKey, stoppingToken);
                if (leaderLock is null)
                {
                    logger.LogTrace("Demo-mode seed lock held by another replica; will retry.");
                }
                else if (await TrySeedAsync(stoppingToken))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Demo-mode content seeding attempt {Attempt}/{Max} failed.", attempt, MaxAttempts);
            }

            try
            {
                await Task.Delay(RetryDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        logger.LogWarning("Demo-mode content was not seeded after {Max} attempts (virtual-devices unavailable?).", MaxAttempts);
    }

    private async Task<bool> TrySeedAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var demoHomeExists = await dbContext.Homes.AnyAsync(h => h.Id == DemoSeed.DemoIds.DemoHomeId, cancellationToken);
        var demoUserExists = await dbContext.Users.AnyAsync(u => u.Id == DemoSeed.DemoIds.DemoUserId, cancellationToken);
        if (!demoHomeExists || !demoUserExists)
        {
            return false;
        }

        var adminId = await dbContext.Users
            .Where(u => u.IsBuiltInAdministrator)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var workflowOwnerId = adminId == Guid.Empty ? DemoSeed.DemoIds.DemoUserId : adminId;

        var seeder = scope.ServiceProvider.GetRequiredService<IDemoContentSeeder>();
        var target = new DemoContentTarget(
            HomeId: DemoSeed.DemoIds.DemoHomeId,
            OwnerUserId: DemoSeed.DemoIds.DemoUserId,
            WorkflowOwnerUserId: workflowOwnerId,
            ManageFavorites: true);

        var result = await seeder.SeedAsync(target, cancellationToken);
        if (result.Outcome == DemoSeedOutcome.Seeded)
        {
            LogDemoModeContentSeededDevices(logger, result.DeviceCount);
            return true;
        }

        LogDemoModeContentSeedingNot(logger, result.Outcome);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo-mode content seeded ({DeviceCount} devices).")]
    private static partial void LogDemoModeContentSeededDevices(ILogger logger, int deviceCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo-mode content seeding not ready yet ({Outcome}); will retry.")]
    private static partial void LogDemoModeContentSeedingNot(ILogger logger, DemoSeedOutcome outcome);
}
