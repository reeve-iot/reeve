using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class RetiredDevicePurger(
    ReeveDbContext db,
    IDeviceModelGate modelGate,
    IEnumerable<IDeviceReferenceSource> referenceSources,
    ILogicalDeviceRealtimeNotifier notifier,
    IDeviceHistorySweepSignal historySweep,
    IDeviceModelAlerts deviceAlerts,
    ILogger<RetiredDevicePurger> logger)
{
    private readonly IDeviceReferenceSource[] sources = referenceSources.ToArray();

    public async Task<int> PurgeAsync(TimeSpan retention, DateTimeOffset now, CancellationToken cancellationToken,
        int maxRemovals = 100, int maxExamined = 200, RetiredDevicePurgeCursor? cursor = null)
    {
        cursor ??= new RetiredDevicePurgeCursor();
        var cutoff = now - retention;
        var window = await db.LogicalDevices.AsNoTracking().Where(device => device.RetiredAtUtc != null
            && device.RetiredAtUtc < cutoff).OrderBy(device => device.RetiredAtUtc).ThenBy(device => device.Id)
            .Select(device => device.Id).Skip(cursor.Kept).Take(maxExamined).ToListAsync(cancellationToken);
        var removed = 0;
        var kept = 0;
        var examinedAll = true;
        foreach (var id in window)
        {
            if (removed >= maxRemovals) { examinedAll = false; break; }
            try
            {
                if (await PurgeOneAsync(id, cutoff, cancellationToken)) { removed++; continue; }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                logger.LogWarning(exception, "Purging retired device {DeviceId} failed; the other candidates continue.", id);
            }
            kept++;
        }
        cursor.Kept = examinedAll && window.Count < maxExamined ? 0 : cursor.Kept + kept;
        return removed;
    }

    private async Task<bool> PurgeOneAsync(Guid id, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await modelGate.LockForModelChangeAsync([], [id], cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR UPDATE", cancellationToken);
        var device = await db.LogicalDevices.Include(item => item.Sources)
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (device is null || device.Sources.Count != 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        var hasReferences = (await ReadReferencesAsync(id, cancellationToken)).Any(RetiredDeviceReferences.Keeps);
        var hasMeter = await db.UtilityMeters.AnyAsync(meter => meter.SourceDeviceId == id, cancellationToken);
        if (!RetiredDevicePurgeEligibility.CanPurge(device.IsRetired, device.RetiredAtUtc, cutoff, hasReferences, hasMeter))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var leftHelpers = await db.Helpers.AsNoTracking().Where(helper => helper.AttachedToLogicalDeviceId == id).Select(helper => helper.Name)
            .ToListAsync(cancellationToken);
        if (leftHelpers.Count > 0)
            logger.LogWarning("Retired device {DeviceId} is purged together with {Count} attached helper(s) a collapse left on it: {Helpers}.",
                id, leftHelpers.Count, string.Join(", ", leftHelpers));
        await LogicalDeviceRemoval.RemoveRowsAsync(db, device, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        historySweep.Request();
        await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(id), cancellationToken);
        await deviceAlerts.SyncDevicesAsync([id], cancellationToken);
        return true;
    }

    private async Task<IReadOnlyList<DeviceReference>> ReadReferencesAsync(Guid id, CancellationToken cancellationToken)
    {
        var references = new List<DeviceReference>();
        foreach (var source in sources)
            references.AddRange(await source.ReadForDeviceAsync(id, cancellationToken));
        return references;
    }
}

public sealed class RetiredDevicePurgeCursor
{
    internal int Kept { get; set; }
}
