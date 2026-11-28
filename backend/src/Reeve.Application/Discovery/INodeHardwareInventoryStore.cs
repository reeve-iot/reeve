using Reeve.Domain.Entities;

namespace Reeve.Application.Discovery;

public interface INodeHardwareInventoryStore
{
    Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct);

    Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct);

    Task SaveChangesAsync(CancellationToken ct);

    Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct);

    Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct);

    Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct);
}
