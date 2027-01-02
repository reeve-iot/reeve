using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices;

internal sealed class RemovedPluginInstanceDevices(
    IDeviceModelGate modelGate, IBusinessEvents events, IActiveSourceSwitches switches, ISystemClock clock)
    : IFollow<PluginInstanceRemoved>
{
    public async Task HandleAsync(PluginInstanceRemoved happened, IEventContext context, CancellationToken ct)
    {
        var db = context.Database;
        var instanceId = happened.InstanceId;
        var sourceIds = await SourceIdsAsync(db, instanceId, ct);
        if (sourceIds.Count == 0) return;

        await LockAsync(db, instanceId, sourceIds, ct);
        var devices = await db.LogicalDevices
            .Include(device => device.Sources)
            .Where(device => device.Sources.Any(source => source.PluginInstanceId == instanceId))
            .ToListAsync(ct);

        var emptied = new List<LogicalDevice>();
        var switched = new List<Guid>();
        foreach (var device in devices.OrderBy(device => device.Id))
        {
            var leaving = device.Sources.Where(source => source.PluginInstanceId == instanceId).ToList();
            if (device.Sources.Count == leaving.Count)
                emptied.Add(device);
            else if (await DetachAsync(db, device, leaving, ct))
                switched.Add(device.Id);
        }

        await LogicalDeviceRemoval.RemoveAsync(db, events, emptied, ct);
        await db.SaveChangesAsync(ct);
        await modelGate.SettleChannelLabelsAsync(ct);
        context.AfterCommit(_ => switches.AnnounceAsync(switched));
    }

    private async Task LockAsync(ReeveDbContext db, Guid instanceId, List<Guid> sourceIds, CancellationToken ct)
    {
        await modelGate.LockForModelChangeAsync(sourceIds, [], ct);
        var deviceIds = await db.DeviceSources.AsNoTracking()
            .Where(source => source.PluginInstanceId == instanceId)
            .Select(source => EF.Property<Guid>(source, "LogicalDeviceId"))
            .Distinct()
            .ToArrayAsync(ct);
        await DeviceModelLock.TakeAsync(db, ct);
        await db.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM core.logical_devices WHERE "Id" = ANY({deviceIds}) ORDER BY "Id" FOR UPDATE""", ct);
        if (!(await SourceIdsAsync(db, instanceId, ct)).All(sourceIds.Contains))
            throw new InvalidOperationException(
                $"Plugin instance {instanceId} gained device sources while its removal was locking them.");
    }

    private async Task<bool> DetachAsync(
        ReeveDbContext db, LogicalDevice device, List<DeviceSource> leaving, CancellationToken ct)
    {
        var now = clock.UtcNow > device.UpdatedAtUtc ? clock.UtcNow : device.UpdatedAtUtc;
        var leavingIds = leaving.Select(source => source.Id).ToList();
        await CollapseStuckAlerts.NoteSourcesAsync(db, events,
            db.DeviceSources.Where(source => leavingIds.Contains(source.Id)), ct);
        var previousActiveSourceId = device.ActiveSourceId;
        foreach (var source in leaving.OrderBy(source => source.Id))
        {
            await modelGate.RecordSourceRemovedInTransactionAsync(device.Id, source.Id, ct);
            db.DeviceSources.Remove(device.DetachSource(source.Id, now));
        }

        return ActiveSourceSelection.Switched(previousActiveSourceId, device.ActiveSourceId);
    }

    private static Task<List<Guid>> SourceIdsAsync(ReeveDbContext db, Guid instanceId, CancellationToken ct) =>
        db.DeviceSources.AsNoTracking()
            .Where(source => source.PluginInstanceId == instanceId)
            .Select(source => source.Id)
            .ToListAsync(ct);
}
