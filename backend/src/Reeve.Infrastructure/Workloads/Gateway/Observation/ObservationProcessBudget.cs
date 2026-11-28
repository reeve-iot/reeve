namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationProcessBudget(long capacityBytes)
{
    private long _used;
    private long _overReleases;

    public long CapacityBytes { get; } = capacityBytes;

    public long UsedBytes => Interlocked.Read(ref _used);

    internal long OverReleases => Interlocked.Read(ref _overReleases);

    public bool TryReserve(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        while (true)
        {
            var used = Interlocked.Read(ref _used);
            if (bytes > CapacityBytes - used) return false;
            if (Interlocked.CompareExchange(ref _used, used + bytes, used) == used) return true;
        }
    }

    public void Release(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        while (true)
        {
            var used = Interlocked.Read(ref _used);
            if (Interlocked.CompareExchange(ref _used, Math.Max(0, used - bytes), used) != used) continue;
            if (bytes > used) Interlocked.Increment(ref _overReleases);
            return;
        }
    }
}
