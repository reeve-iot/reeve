using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Orleans;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record PoolMembershipChange([property: JsonPropertyName("poolId")] string PoolId);

public sealed class PoolMembershipCopies : IPoolMembership, IDisposable
{
    private readonly IPoolMembership stored;
    private readonly IClusterBus bus;
    private readonly IDisposable subscription;
    private readonly ConcurrentDictionary<string, MembershipTableData> copies = new(StringComparer.Ordinal);

    private long epoch;

    public PoolMembershipCopies(IPoolMembership stored, IClusterBus bus)
    {
        this.stored = stored;
        this.bus = bus;
        subscription = bus.Subscribe<PoolMembershipChange>(
            ClusterChannels.PoolMembershipChanged,
            (change, _) =>
            {
                Drop(change.PoolId);
                return Task.CompletedTask;
            },
            _ =>
            {
                DropAll();
                return Task.CompletedTask;
            });
    }

    public async Task<MembershipTableData> ReadAllAsync(string poolId, CancellationToken cancellationToken)
    {
        if (copies.TryGetValue(poolId, out var copy))
        {
            return copy;
        }

        var before = Interlocked.Read(ref epoch);
        var read = await stored.ReadAllAsync(poolId, cancellationToken).ConfigureAwait(false);
        copies[poolId] = read;
        if (Interlocked.Read(ref epoch) != before)
        {
            copies.TryRemove(KeyValuePair.Create(poolId, read));
        }

        return read;
    }

    public void Changed(string poolId)
    {
        Drop(poolId);
        _ = bus.PublishAsync(ClusterChannels.PoolMembershipChanged, new PoolMembershipChange(poolId));
    }

    public void Dispose() => subscription.Dispose();

    private void Drop(string poolId)
    {
        Interlocked.Increment(ref epoch);
        copies.TryRemove(poolId, out _);
    }

    private void DropAll()
    {
        Interlocked.Increment(ref epoch);
        copies.Clear();
    }
}
