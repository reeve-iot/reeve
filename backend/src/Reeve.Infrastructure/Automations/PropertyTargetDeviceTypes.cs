using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations;

internal sealed class PropertyTargetDeviceTypes(ReeveDbContext db) : IPropertyTargetDeviceTypes
{
    public async Task<IReadOnlyDictionary<Guid, DeviceType>> ReadLiveAsync(
        IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Count == 0)
            return new Dictionary<Guid, DeviceType>();

        var stored = await db.LogicalDevices.AsNoTracking()
            .Where(d => deviceIds.Contains(d.Id) && d.RetiredAtUtc == null)
            .Select(d => new { d.Id, d.DeviceType })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return stored.ToDictionary(
            d => d.Id,
            d => Enum.TryParse<DeviceType>(d.DeviceType, ignoreCase: true, out var type) ? type : DeviceType.Unknown);
    }
}
