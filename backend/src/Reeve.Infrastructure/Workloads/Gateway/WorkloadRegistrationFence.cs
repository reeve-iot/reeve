using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadRegistrationFence
{
    bool IsFenced(Guid instanceId, out string? reason);
}

public interface IWorkloadFenceHold : IDisposable
{
    bool Expired { get; }
}

public sealed class WorkloadRegistrationFence(TimeProvider time) : IWorkloadRegistrationFence
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<FenceHold, byte>> held = new();

    public bool IsFenced(Guid instanceId, out string? reason)
    {
        reason = null;
        if (!held.TryGetValue(instanceId, out var holds))
        {
            return false;
        }

        foreach (var hold in holds.Keys)
        {
            if (!hold.Expired)
            {
                reason = hold.Reason;
                return true;
            }
        }

        return false;
    }

    public IWorkloadFenceHold Hold(IReadOnlyCollection<Guid> instanceIds, string reason, TimeSpan maxHold)
    {
        ArgumentNullException.ThrowIfNull(instanceIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxHold, TimeSpan.Zero);

        var hold = new FenceHold(this, reason, time, time.GetTimestamp(), maxHold, [.. instanceIds]);
        foreach (var instanceId in hold.Instances)
        {
            held.GetOrAdd(instanceId, static _ => new ConcurrentDictionary<FenceHold, byte>())[hold] = 0;
        }

        return hold;
    }

    private void Release(FenceHold hold)
    {
        foreach (var instanceId in hold.Instances)
        {
            if (!held.TryGetValue(instanceId, out var holds))
            {
                continue;
            }

            holds.TryRemove(hold, out _);
            if (holds.IsEmpty)
            {
                ((ICollection<KeyValuePair<Guid, ConcurrentDictionary<FenceHold, byte>>>)held)
                    .Remove(new KeyValuePair<Guid, ConcurrentDictionary<FenceHold, byte>>(instanceId, holds));
            }
        }
    }

    private sealed class FenceHold(
        WorkloadRegistrationFence owner,
        string reason,
        TimeProvider time,
        long startedAt,
        TimeSpan maxHold,
        IReadOnlyList<Guid> instances) : IWorkloadFenceHold
    {
        public string Reason { get; } = reason;

        public IReadOnlyList<Guid> Instances { get; } = instances;

        public bool Expired => time.GetElapsedTime(startedAt) >= maxHold;

        public void Dispose() => owner.Release(this);
    }
}
