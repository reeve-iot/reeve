namespace Reeve.Adapters.Protocol.Session;

/// <summary>A bounded, thread-safe de-dup window over frame <c>messageId</c>s for the session's
/// at-least-once contract. Per-connection and best-effort with FIFO eviction, not an exactly-once store.</summary>
public sealed class MessageDeduplicator
{
    /// <summary>Default number of recent message ids to remember.</summary>
    public const int DefaultCapacity = 4096;

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly HashSet<string> _seen;
    private readonly Queue<string> _order;

    public MessageDeduplicator(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be positive.");

        _capacity = capacity;
        _seen = new HashSet<string>(capacity, StringComparer.Ordinal);
        _order = new Queue<string>(capacity);
    }

    /// <summary>The bounded number of recent ids retained.</summary>
    public int Capacity => _capacity;

    /// <summary>The number of ids currently tracked.</summary>
    public int Count
    {
        get { lock (_gate) return _seen.Count; }
    }

    /// <summary>Records <paramref name="messageId"/> as seen: <c>true</c> on first sighting (process the
    /// frame), <c>false</c> for a duplicate (drop it). Adding past <see cref="Capacity"/> evicts the oldest.</summary>
    public bool TrySee(string messageId)
    {
        ArgumentNullException.ThrowIfNull(messageId);

        lock (_gate)
        {
            if (!_seen.Add(messageId))
                return false;

            _order.Enqueue(messageId);
            if (_order.Count > _capacity)
            {
                var evicted = _order.Dequeue();
                _seen.Remove(evicted);
            }

            return true;
        }
    }

    /// <summary>Whether <paramref name="messageId"/> is in the window, <b>without</b> recording it.</summary>
    public bool HasSeen(string messageId)
    {
        ArgumentNullException.ThrowIfNull(messageId);
        lock (_gate) return _seen.Contains(messageId);
    }

    /// <summary>Clears the window.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _seen.Clear();
            _order.Clear();
        }
    }
}
