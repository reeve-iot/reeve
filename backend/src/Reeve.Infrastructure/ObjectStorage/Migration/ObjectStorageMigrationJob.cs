using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageMigrationJob(
    IServiceScopeFactory scopeFactory,
    MigrationStatusCache statusCache,
    ObjectStorageMigrationEngine engine,
    TimeProvider time,
    ILogger<ObjectStorageMigrationJob> logger) : IOwnedJob
{
    public const string Key = "object-storage-migration";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim trigger = new(initialCount: 0, maxCount: 1);
    private TimeSpan postponedRetryDelay = InitialRetryDelay;

    internal bool HasPendingTrigger => trigger.CurrentCount > 0;

    internal bool TryConsumePendingTrigger() => trigger.Wait(0);

    public void Trigger()
    {
        try
        {
            if (trigger.CurrentCount == 0)
            {
                trigger.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await RunPassAsync(context, stop).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException
                    && (exception is not OperationCanceledException || !stop.IsCancellationRequested))
                {
                    logger.LogError(exception, "An object-storage migration pass failed; the next one retries.");
                }

                await trigger.WaitAsync(PollInterval, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    internal async Task RunPassAsync(OwnedContext context, CancellationToken ct)
    {
        var retry = await DrivePendingAsync(context, ct).ConfigureAwait(false);
        if (retry)
        {
            await RetryAfterPostponementAsync(ct).ConfigureAwait(false);
        }
        else
        {
            postponedRetryDelay = InitialRetryDelay;
        }
    }

    private async Task RetryAfterPostponementAsync(CancellationToken ct)
    {
        var delay = postponedRetryDelay;
        await Task.Delay(delay, time, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        postponedRetryDelay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        Trigger();
    }

    private async Task<bool> DrivePendingAsync(OwnedContext context, CancellationToken ct)
    {
        Guid id;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var pending = await db.ObjectStorageMigrations
                .AsNoTracking()
                .Where(m => m.Status != ObjectStorageMigrationStatus.Done
                         && m.Status != ObjectStorageMigrationStatus.Failed)
                .OrderBy(m => m.Sequence)
                .Select(m => new { m.Id, m.Status })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            if (pending is null)
            {
                return false;
            }

            id = pending.Id;
            statusCache.UpdateMigrationStatus(pending.Id, pending.Status);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            logger.LogError(ex, "Failed to scan for pending migrations.");
            return false;
        }

        var outcome = await engine.RunAsync(id, context, ct).ConfigureAwait(false);

        try
        {
            await statusCache.RefreshAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            logger.LogError(ex, "Failed to refresh MigrationStatusCache after migration {MigrationId}.", id);
        }

        return outcome == ObjectStorageMigrationRunOutcome.Postponed;
    }
}
