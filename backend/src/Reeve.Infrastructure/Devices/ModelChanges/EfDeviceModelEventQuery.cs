using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Authorization;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class EfDeviceModelEventQuery(ReeveDbContext db, IAuthorizationService authorizationService,
    IOptions<DeviceModelOptions> options, TimeProvider timeProvider, ILogger<EfDeviceModelEventQuery> logger) : IDeviceModelEventQuery
{
    public async Task<IReadOnlyList<DeviceModelEventRead>> ReadForDeviceAsync(Guid deviceId, int limit, CancellationToken cancellationToken)
    {
        var notBefore = timeProvider.GetUtcNow() - options.Value.EventRetention;
        var rows = await db.DeviceModelEvents.AsNoTracking()
            .Where(e => e.DeviceId == deviceId && e.CreatedAtUtc >= notBefore)
            .OrderByDescending(e => e.CreatedAtUtc).ThenByDescending(e => e.Id)
            .Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row => Project(row, logger)).ToArray();
    }

    public async Task<DeviceHistoryAccess> ReadDeviceAccessAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        if (!await db.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == deviceId, cancellationToken).ConfigureAwait(false))
            return DeviceHistoryAccess.Removed;
        var accessible = await authorizationService.GetAccessibleDevicesFilterAsync(userId, cancellationToken).ConfigureAwait(false);
        return await db.LogicalDevices.AsNoTracking().Where(d => d.Id == deviceId).Where(accessible)
            .AnyAsync(cancellationToken).ConfigureAwait(false) ? DeviceHistoryAccess.Visible : DeviceHistoryAccess.Hidden;
    }

    internal static DeviceModelEventRead Project(DeviceModelEvent row, ILogger? logger)
    {
        IReadOnlyList<DescriptorDelta> deltas;
        try
        {
            deltas = JsonSerializer.Deserialize<DescriptorDelta[]>(row.Deltas, CapabilityDescriptorSerialization.Options)
                ?.Where(delta => delta is not null).ToArray() ?? [];
        }
        catch (JsonException exception)
        {
            logger?.LogWarning(exception, "Listing model event {ModelEventId} without its malformed deltas.", row.Id);
            deltas = [];
        }
        return new DeviceModelEventRead(row, deltas, ChannelRenumberMapReader.Read(row.Deltas, row.Id, logger));
    }
}
