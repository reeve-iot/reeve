using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class EfCollapseStuckFacts(ReeveDbContext db) : ICollapseStuckFacts
{
    public async Task<CollapseStuckFacts?> ReadAsync(Guid sourceId, IReadOnlyCollection<string> replacedSourceIds, CancellationToken cancellationToken)
    {
        var source = await db.DeviceSources.AsNoTracking().Where(s => s.Id == sourceId)
            .Select(s => new { s.PluginInstanceId, s.ExternalId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (source is null) return null;
        var deviceName = await db.LogicalDevices.AsNoTracking().Where(d => d.Sources.Any(s => s.Id == sourceId)).Select(d => d.FriendlyName)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var replaced = await db.DeviceSources.AsNoTracking()
            .Where(s => s.PluginInstanceId == source.PluginInstanceId && replacedSourceIds.Contains(s.ExternalId))
            .OrderBy(s => s.ExternalId).Select(s => s.FriendlyName ?? s.ReportedName ?? s.ExternalId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new CollapseStuckFacts(source.PluginInstanceId, source.ExternalId, deviceName ?? source.ExternalId, replaced);
    }

    public async Task<IReadOnlySet<Guid>> ReadLiveJobIdsAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken)
    {
        if (jobIds.Count == 0) return new HashSet<Guid>();
        var live = await db.DeviceModelJobs.AsNoTracking()
            .Where(j => j.Kind == DeviceModelJobKinds.Collapse && jobIds.Contains(j.Id)
                && (j.State == DeviceModelJobStates.Queued || j.State == DeviceModelJobStates.Running)
                && db.DeviceSources.Any(s => s.Id == j.SourceId))
            .Select(j => j.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return live.ToHashSet();
    }

    public async Task<IReadOnlyList<DeviceModelJob>> ReadStuckJobsAsync(int threshold, DateTimeOffset now, CancellationToken cancellationToken)
        => await db.DeviceModelJobs.AsNoTracking()
            .Where(j => j.Kind == DeviceModelJobKinds.Collapse && j.Attempts >= threshold
                && (j.State == DeviceModelJobStates.Queued || (j.State == DeviceModelJobStates.Running && j.LeaseUntilUtc <= now))
                && db.DeviceSources.Any(s => s.Id == j.SourceId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
}
