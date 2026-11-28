using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Reeve.Application.Discovery;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class FakeNodeHardwareInventoryStore : INodeHardwareInventoryStore
{
    private readonly List<NodeHardwareInventoryItem> items = new();
    private readonly Func<DateTimeOffset> now;
    private readonly TimeSpan freshnessWindow;

    public FakeNodeHardwareInventoryStore(DateTimeOffset now, int inventoryTtlMinutes = 60)
        : this(() => now, inventoryTtlMinutes)
    {
    }

    public FakeNodeHardwareInventoryStore(Func<DateTimeOffset> now, int inventoryTtlMinutes = 60)
    {
        this.now = now;
        freshnessWindow = TimeSpan.FromMinutes(Math.Max(1, inventoryTtlMinutes));
    }

    public int PathLookups { get; private set; }

    public FakeNodeHardwareInventoryStore With(
        string nodeName, string devicePath, string? attributesJson, TimeSpan? age = null)
    {
        var seen = now() - (age ?? TimeSpan.Zero);
        items.Add(new NodeHardwareInventoryItem(
            Guid.NewGuid(), nodeName, "gpu-render", devicePath, "GPU", attributesJson, seen, seen));
        return this;
    }

    public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
        Task.FromResult(items.FirstOrDefault(i => i.NodeName == nodeName && i.DevicePath == devicePath));

    public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct)
    {
        items.Add(item);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
            Fresh().Where(i => i.NodeName == nodeName).OrderBy(i => i.DevicePath).ToList());

    public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
            Fresh().OrderBy(i => i.NodeName).ThenBy(i => i.DevicePath).ToList());

    public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct)
    {
        PathLookups++;
        return Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
            Fresh().Where(i => i.DevicePath == devicePath).OrderBy(i => i.NodeName).ToList());
    }

    private IEnumerable<NodeHardwareInventoryItem> Fresh()
    {
        var cutoff = now() - freshnessWindow;
        return items.Where(i => i.LastSeenUtc >= cutoff);
    }
}
