using System.Collections.Concurrent;

namespace Reeve.Api.Logging;

public sealed class StartupLogBuffer
{
    private readonly ConcurrentQueue<StartupLogEntry> entries = new();
    private readonly int capacity;
    private int count;

    public StartupLogBuffer(int capacity = 200)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be positive.");
        }
        this.capacity = capacity;
    }

    public int Capacity => capacity;

    public void Append(StartupLogEntry entry)
    {
        entries.Enqueue(entry);
        var newCount = Interlocked.Increment(ref count);
        while (newCount > capacity && entries.TryDequeue(out _))
        {
            newCount = Interlocked.Decrement(ref count);
        }
    }

    public IReadOnlyList<StartupLogEntry> GetRecent(int max)
        => GetRecent(max, out _);

    public IReadOnlyList<StartupLogEntry> GetRecent(int max, out bool truncated)
    {
        truncated = false;
        if (max <= 0)
        {
            return Array.Empty<StartupLogEntry>();
        }
        var snapshot = entries.ToArray();
        if (snapshot.Length <= max)
        {
            return snapshot;
        }
        truncated = true;
        return snapshot[^max..];
    }
}

public sealed record StartupLogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Message,
    string? Exception);
