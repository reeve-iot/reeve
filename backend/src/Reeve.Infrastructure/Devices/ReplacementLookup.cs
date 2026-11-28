using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

internal sealed class ReplacementLookup
{
    public static readonly ReplacementLookup Empty = new(new Dictionary<Guid, string>(), new HashSet<Guid>());

    private readonly IReadOnlyDictionary<Guid, string> visibleNames;
    private readonly IReadOnlySet<Guid> existing;

    private ReplacementLookup(IReadOnlyDictionary<Guid, string> visibleNames, IReadOnlySet<Guid> existing)
    {
        this.visibleNames = visibleNames;
        this.existing = existing;
    }

    public static async Task<ReplacementLookup> ReadAsync(ReeveDbContext readDb, IEnumerable<LogicalDevice> devices,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlySet<Guid>>> viewable, CancellationToken cancellationToken)
    {
        var ids = devices.Where(device => device.IsRetired).Select(device => device.ReplacedByDeviceId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return Empty;
        var rows = await readDb.LogicalDevices.AsNoTracking().Where(device => ids.Contains(device.Id))
            .Select(device => new { device.Id, device.FriendlyName }).ToListAsync(cancellationToken);
        var existingIds = rows.Select(row => row.Id).ToHashSet();
        var visible = existingIds.Count == 0 ? new HashSet<Guid>() : await viewable(existingIds);
        return new ReplacementLookup(rows.Where(row => visible.Contains(row.Id)).ToDictionary(row => row.Id, row => row.FriendlyName), existingIds);
    }

    public bool TryGetVisible(LogicalDevice device, out Guid id, out string name)
    {
        id = device.ReplacedByDeviceId ?? Guid.Empty;
        name = string.Empty;
        return device.IsRetired && id != Guid.Empty && visibleNames.TryGetValue(id, out name!);
    }

    public bool IsRemoved(LogicalDevice device) =>
        device.IsRetired && (device.ReplacedByDeviceId is not { } id || !existing.Contains(id));
}
