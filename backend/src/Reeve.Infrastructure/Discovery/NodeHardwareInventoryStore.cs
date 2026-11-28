using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Discovery;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Discovery;

public sealed class NodeHardwareInventoryStore : INodeHardwareInventoryStore
{
    private readonly ReeveDbContext _db;
    private readonly ISystemClock _clock;
    private readonly TimeSpan _freshnessWindow;

    public NodeHardwareInventoryStore(ReeveDbContext db, IOptions<DiscoveryOptions> options, ISystemClock clock)
    {
        _db = db;
        _clock = clock;
        _freshnessWindow = TimeSpan.FromMinutes(Math.Max(1, options.Value.InventoryTtlMinutes));
    }

    public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
        _db.NodeHardwareInventoryItems
            .FirstOrDefaultAsync(e => e.NodeName == nodeName && e.DevicePath == devicePath, ct);

    public async Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct) =>
        await _db.NodeHardwareInventoryItems.AddAsync(item, ct);

    public Task SaveChangesAsync(CancellationToken ct) => _db.SaveChangesAsync(ct);

    public async Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct)
    {
        var cutoff = _clock.UtcNow - _freshnessWindow;
        return await _db.NodeHardwareInventoryItems
            .Where(e => e.NodeName == nodeName && e.LastSeenUtc >= cutoff)
            .OrderBy(e => e.DevicePath)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct)
    {
        var cutoff = _clock.UtcNow - _freshnessWindow;
        return await _db.NodeHardwareInventoryItems
            .Where(e => e.LastSeenUtc >= cutoff)
            .OrderBy(e => e.NodeName)
            .ThenBy(e => e.DevicePath)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct)
    {
        var cutoff = _clock.UtcNow - _freshnessWindow;
        return await _db.NodeHardwareInventoryItems
            .Where(e => e.DevicePath == devicePath && e.LastSeenUtc >= cutoff)
            .OrderBy(e => e.NodeName)
            .ToListAsync(ct);
    }
}
