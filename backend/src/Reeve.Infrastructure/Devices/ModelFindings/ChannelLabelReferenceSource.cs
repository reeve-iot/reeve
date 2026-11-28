using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class ChannelLabelReferenceSource(ReeveDbContext db) : IDeviceReferenceSource
{
    public string ObjectType => "device";

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var labels = await db.DeviceChannelLabels.AsNoTracking().Where(label => label.LogicalDeviceId == deviceId)
            .ToListAsync(cancellationToken);
        return labels.Select(label => new DeviceReference("device", deviceId,
            $"label:{label.CapabilityKey}:{label.ChannelIndex}", deviceId, label.CapabilityKey, label.ChannelIndex, null, DeviceReferenceKind.ChannelLabel)).ToArray();
    }

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectAsync(Guid objectId, CancellationToken cancellationToken) =>
        await ReadForDeviceAsync(objectId, cancellationToken);
}
