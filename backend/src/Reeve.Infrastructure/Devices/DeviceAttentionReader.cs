using Microsoft.EntityFrameworkCore;
using Reeve.Application.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public sealed record DeviceAttentionSource(Guid Id, SourceHealth Health, int Priority, Guid PluginInstanceId, bool OfflineByHost) : IFailoverCandidate;

public sealed record DeviceAttentionRow(Guid DeviceId, FailoverPolicy FailoverPolicy, Guid? LastActiveSourceId, IReadOnlyList<DeviceAttentionSource> Sources);

public sealed record DevicesAttention(int Devices, int SourceLost, int ReportedOffline);

public sealed class DeviceAttentionReader(ReeveDbContext db, IAlertQuery alerts)
{
    public async Task<DevicesAttention> ReadAsync(
        AlertViewer viewer, IReadOnlySet<Guid> enabledInstances, IReadOnlySet<Guid> sessionLostInstances, CancellationToken cancellationToken)
    {
        var rows = await db.LogicalDevices.AsNoTracking()
            .Where(device => device.RetiredAtUtc == null)
            .Select(device => new
            {
                device.Id,
                device.FailoverPolicy,
                device.LastActiveSourceId,
                Sources = device.Sources.Select(source => new { source.Id, source.Health, source.Priority, source.PluginInstanceId, source.OfflineByHost }).ToList(),
            })
            .ToListAsync(cancellationToken);
        var inView = await alerts.DevicesInViewAsync(viewer, rows.Select(row => row.Id).ToArray(), cancellationToken);
        return Classify(
            rows.Where(row => inView.Contains(row.Id)).Select(row => new DeviceAttentionRow(row.Id, row.FailoverPolicy, row.LastActiveSourceId,
                row.Sources.Select(source => new DeviceAttentionSource(source.Id, source.Health, source.Priority, source.PluginInstanceId, source.OfflineByHost)).ToArray())).ToArray(),
            enabledInstances,
            sessionLostInstances);
    }

    public static DevicesAttention Classify(
        IReadOnlyCollection<DeviceAttentionRow> devices, IReadOnlySet<Guid> enabledInstances, IReadOnlySet<Guid> sessionLostInstances)
    {
        var sourceLost = 0;
        var reportedOffline = 0;
        foreach (var device in devices)
        {
            var activeId = ActiveSourceSelection.Select(device.Sources, device.FailoverPolicy, device.LastActiveSourceId);
            if (activeId is not null)
            {
                var active = device.Sources.First(source => source.Id == activeId);
                if (enabledInstances.Contains(active.PluginInstanceId) && sessionLostInstances.Contains(active.PluginInstanceId))
                    sourceLost++;
            }
            else if (device.Sources.Any(source => source.OfflineByHost && enabledInstances.Contains(source.PluginInstanceId)))
            {
                sourceLost++;
            }
            else if (device.Sources.Any(source => enabledInstances.Contains(source.PluginInstanceId)))
            {
                reportedOffline++;
            }
        }

        return new DevicesAttention(devices.Count, sourceLost, reportedOffline);
    }
}
