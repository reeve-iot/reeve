using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class ChannelLabelReferenceSource(ReeveDbContext db) : IDeviceReferenceSource
{
    public string ObjectType => "device";

    public Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
        ReadForObjectsAsync([deviceId], cancellationToken);

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        var labels = await db.DeviceChannelLabels.AsNoTracking().Where(label => objectIds.Contains(label.LogicalDeviceId))
            .ToListAsync(cancellationToken);
        return labels.Select(label => new DeviceReference("device", label.LogicalDeviceId,
            $"label:{label.CapabilityKey}:{label.ChannelIndex}", label.LogicalDeviceId, label.CapabilityKey, label.ChannelIndex, null,
            DeviceReferenceKind.ChannelLabel)).ToArray();
    }
}
