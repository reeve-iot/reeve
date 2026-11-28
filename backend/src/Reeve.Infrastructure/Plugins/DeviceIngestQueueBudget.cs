namespace Reeve.Infrastructure.Plugins;

public class DeviceIngestQueueBudget
{
    private long _reservedBytes;
    private long _droppedCount;
    public DeviceIngestQueueBudget() { }

    internal long ReservedBytes => Interlocked.Read(ref _reservedBytes);
    internal long DroppedCount => Interlocked.Read(ref _droppedCount);

    internal bool TryReserve(long bytes, long limit)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _reservedBytes);
            if (bytes > limit - current) return false;
            if (Interlocked.CompareExchange(ref _reservedBytes, current + bytes, current) == current) return true;
        }
    }

    internal void Release(long bytes) => Interlocked.Add(ref _reservedBytes, -bytes);

    internal void RecordDropped(long count = 1)
    {
        Interlocked.Add(ref _droppedCount, count);

    }
}
