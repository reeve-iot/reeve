using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Discovery;

public sealed class DiscoveryCleanupJob(
    IServiceScopeFactory scopeFactory,
    IOptions<DiscoveryOptions> options,
    ILogger<DiscoveryCleanupJob> logger,
    ISystemClock clock,
    TimeProvider time) : IOwnedJob
{
    public const string Key = "discovery-cleanup";

    internal static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan GracePeriod = TimeSpan.FromMinutes(30);

    private readonly DiscoveryOptions opts = options.Value;

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        logger.LogInformation("Discovery cleanup job starting. Interval: 24h, MaxCandidates: {Cap}.", opts.MaxCandidates);

        using var timer = new PeriodicTimer(CleanupInterval, time);
        try
        {
            do
            {
                await RunCleanupAsync(context, stop).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task RunCleanupAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var discoveryStorage = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("discovery");

            var now = clock.UtcNow;
            var graceThreshold = now - GracePeriod;

            var expiredCandidates = await db.DiscoveredCandidates
                .Where(c =>
                    c.ExpiresAtUtc < now &&
                    (c.DismissedAtUtc != null || c.ExpiresAtUtc < graceThreshold))
                .Select(c => new { c.Id, c.Type, c.Identifier })
                .ToListAsync(cancellationToken);

            if (expiredCandidates.Count > 0)
            {
                foreach (var candidate in expiredCandidates)
                {
                    context.EnsureOwner();
                    await DeleteObjectStorageEntryAsync(discoveryStorage, candidate.Type, candidate.Identifier, cancellationToken);
                }

                var expiredIds = expiredCandidates.Select(c => c.Id).ToList();
                context.EnsureOwner();
                var deleted = await db.DiscoveredCandidates
                    .Where(c => expiredIds.Contains(c.Id))
                    .ExecuteDeleteAsync(cancellationToken);

                logger.LogInformation("Discovery cleanup deleted {Count} expired candidate rows.", deleted);
            }

            var totalCount = await db.DiscoveredCandidates.CountAsync(cancellationToken);
            if (totalCount > opts.MaxCandidates)
            {
                var excess = totalCount - opts.MaxCandidates;
                var evictCandidates = await db.DiscoveredCandidates
                    .OrderBy(c => c.LastSeenUtc)
                    .Select(c => new { c.Id, c.Type, c.Identifier })
                    .Take(excess)
                    .ToListAsync(cancellationToken);

                foreach (var candidate in evictCandidates)
                {
                    context.EnsureOwner();
                    await DeleteObjectStorageEntryAsync(discoveryStorage, candidate.Type, candidate.Identifier, cancellationToken);
                }

                var evictIds = evictCandidates.Select(c => c.Id).ToList();
                context.EnsureOwner();
                var evicted = await db.DiscoveredCandidates
                    .Where(c => evictIds.Contains(c.Id))
                    .ExecuteDeleteAsync(cancellationToken);

                logger.LogInformation(
                    "Discovery cleanup evicted {Count} rows to enforce MaxCandidates cap ({Cap}).",
                    evicted, opts.MaxCandidates);
            }

            var inventoryStaleBefore = now - TimeSpan.FromMinutes(Math.Max(1, opts.InventoryTtlMinutes));
            context.EnsureOwner();
            var stalInventory = await SweepStaleInventoryAsync(db, inventoryStaleBefore, cancellationToken);
            if (stalInventory > 0)
            {
                logger.LogInformation(
                    "Discovery cleanup deleted {Count} stale node-hardware-inventory rows (older than {Ttl}m).",
                    stalInventory, opts.InventoryTtlMinutes);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OwnershipLostException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Discovery cleanup encountered an error.");
        }
    }

    internal static async Task<int> SweepStaleInventoryAsync(
        ReeveDbContext db, DateTimeOffset staleBefore, CancellationToken cancellationToken)
    {
        var stale = await db.NodeHardwareInventoryItems
            .Where(e => e.LastSeenUtc < staleBefore)
            .ToListAsync(cancellationToken);

        if (stale.Count == 0)
        {
            return 0;
        }

        db.NodeHardwareInventoryItems.RemoveRange(stale);
        await db.SaveChangesAsync(cancellationToken);
        return stale.Count;
    }

    private async Task DeleteObjectStorageEntryAsync(IObjectStorage discoveryStorage, string type, string identifier, CancellationToken cancellationToken)
    {
        try
        {
            var storageKey = DiscoveredCandidate.MetadataKey(type, identifier);
            await discoveryStorage.DeleteAsync(storageKey, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Discovery cleanup: failed to delete ObjectStorage entry for ({Type}, {Identifier}). Row delete will still be attempted.",
                type, identifier);
        }
    }
}
