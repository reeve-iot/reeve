using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Discovery;

internal sealed partial class DiscoveryCleanUpStep(
    ReeveDbContext dbContext,
    IObjectStorageProvider objectStorage,
    IOptions<DiscoveryOptions> options,
    TimeProvider time,
    ILogger<DiscoveryCleanUpStep> logger) : IMaintenanceStep
{
    private static readonly TimeSpan GracePeriod = TimeSpan.FromMinutes(30);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var now = time.GetUtcNow();
        var failures = new List<Exception>();
        await RemoveCandidatesAsync(now, failures, stop).ConfigureAwait(false);
        await RemoveStaleInventoryAsync(now, stop).ConfigureAwait(false);

        return failures.Count == 0
            ? new StepOutcome.Done()
            : throw new AggregateException(
                $"The stored details of {failures.Count} discovered device(s) could not be deleted. They stay until the next run.", failures);
    }

    private async Task RemoveCandidatesAsync(DateTimeOffset now, List<Exception> failures, CancellationToken stop)
    {
        var graceThreshold = now - GracePeriod;
        var expired = await dbContext.DiscoveredCandidates
            .Where(c => c.ExpiresAtUtc < now && (c.DismissedAtUtc != null || c.ExpiresAtUtc < graceThreshold))
            .Select(c => new CandidateRow(c.Id, c.Type, c.Identifier))
            .ToListAsync(stop).ConfigureAwait(false);

        var expiredIds = expired.Select(c => c.Id).ToList();
        var remaining = dbContext.DiscoveredCandidates.Where(c => !expiredIds.Contains(c.Id));
        var excess = await remaining.CountAsync(stop).ConfigureAwait(false) - options.Value.MaxCandidates;
        var evicted = excess <= 0
            ? []
            : await remaining
                .OrderBy(c => c.LastSeenUtc)
                .Take(excess)
                .Select(c => new CandidateRow(c.Id, c.Type, c.Identifier))
                .ToListAsync(stop).ConfigureAwait(false);

        var storage = objectStorage.ForCore("discovery");
        var removable = new List<Guid>();
        foreach (var candidate in expired.Concat(evicted))
        {
            try
            {
                await storage.DeleteAsync(DiscoveredCandidate.MetadataKey(candidate.Type, candidate.Identifier), stop).ConfigureAwait(false);
                removable.Add(candidate.Id);
            }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException($"{candidate.Type} {candidate.Identifier}: {failure.Message}", failure));
            }
        }

        if (removable.Count > 0)
        {
            var deleted = await dbContext.DiscoveredCandidates
                .Where(c => removable.Contains(c.Id))
                .ExecuteDeleteAsync(stop).ConfigureAwait(false);
            LogCandidatesDeleted(logger, deleted, options.Value.MaxCandidates);
        }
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} discovered candidates that had expired or exceeded the limit of {Cap}.")]
    private static partial void LogCandidatesDeleted(ILogger logger, int count, int cap);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} node hardware inventory rows not seen for {Ttl} minutes.")]
    private static partial void LogInventoryDeleted(ILogger logger, int count, int ttl);

    private sealed record CandidateRow(Guid Id, string Type, string Identifier);
}
