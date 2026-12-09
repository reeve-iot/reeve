namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationDrainWindow(ObservationLocalSessions owner, Guid instanceId, Guid sessionId) : IDisposable
{
    private int _released;

    internal Guid SessionId { get; } = sessionId;

    internal StreamId? Bound { get; set; }

    internal bool Released => Volatile.Read(ref _released) != 0;

    public void Bind(StreamId openId) => owner.BindWindow(this, instanceId, openId);

    public void Dispose()
    {
        Volatile.Write(ref _released, 1);
        owner.CloseWindow(this, instanceId);
    }
}

internal readonly record struct ObservationOwnerReport(Guid InstanceId, string WorkloadId, bool Complete,
    TimeSpan? PausedFor);

internal sealed class ObservationLocalSessions(TimeProvider time)
{
    public const int ProducedLimit = 16;

    public static readonly TimeSpan DormantAfter = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Entry> _instances = [];
    private long _tracked;

    internal int TrackedInstances
    {
        get { lock (_lock) return _instances.Count; }
    }

    internal int PendingWaiters
    {
        get { lock (_lock) return _instances.Values.Sum(e => e.Waiters.Count); }
    }

    public IDisposable Enter(Guid instanceId, Guid sessionId)
    {
        lock (_lock)
        {
            SweepDormantLocked();
            if (!_instances.TryGetValue(instanceId, out var entry)) _instances[instanceId] = entry = new Entry();
            entry.TouchedAt = time.GetUtcNow();
            entry.Live[sessionId] = entry.Live.GetValueOrDefault(sessionId) + 1;
            if (entry.Produced.Add(sessionId))
            {
                entry.Order.AddLast(sessionId);
                while (entry.Order.Count > ProducedLimit && OldestEnded(entry) is { } oldest)
                {
                    entry.Produced.Remove(oldest.Value);
                    entry.Holes.Remove(oldest.Value);
                    entry.Order.Remove(oldest);
                }
            }

            return new Lease(this, instanceId, sessionId);
        }
    }

    public bool IsLive(Guid instanceId)
    {
        lock (_lock) return _instances.TryGetValue(instanceId, out var entry) && entry.Live.Count > 0;
    }

    public ObservationDrainWindow OpenDrainWindow(Guid instanceId, Guid sessionId = default)
    {
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry)) _instances[instanceId] = entry = new Entry();
            entry.TouchedAt = time.GetUtcNow();
            return entry.Window = new ObservationDrainWindow(this, instanceId, sessionId);
        }
    }

    public bool MayDeliver(Guid instanceId)
    {
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry) || entry.Live.Count == 0) return true;
            return entry.Window is { Bound: null };
        }
    }

    public bool MayRestore(Guid instanceId)
    {
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry) || entry.Live.Count == 0) return true;
            return entry.Window is { Bound: null } window && entry.Live.Keys.All(session => session == window.SessionId);
        }
    }

    public void TrackOwner(Guid instanceId, Guid sessionId, Func<ObservationOwnerReport> report)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry) || !entry.Live.ContainsKey(sessionId)) return;
            entry.Completeness[sessionId] = new Vouch(++_tracked, report);
        }
    }

    public bool? OwnerComplete(Guid instanceId) => Newest(instanceId)?.Report().Complete;

    public IReadOnlyList<ObservationOwnerReport> Owners()
    {
        List<Vouch> newest = [];
        lock (_lock)
        {
            foreach (var entry in _instances.Values)
            {
                Vouch? best = null;
                foreach (var vouch in entry.Completeness.Values)
                    if (best is null || vouch.Seq > best.Seq) best = vouch;
                if (best is not null) newest.Add(best);
            }
        }

        return [.. newest.Select(vouch => vouch.Report())];
    }

    private Vouch? Newest(Guid instanceId)
    {
        Vouch? newest = null;
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry)) return null;
            foreach (var vouch in entry.Completeness.Values)
                if (newest is null || vouch.Seq > newest.Seq) newest = vouch;
        }

        return newest;
    }

    public bool Produced(Guid instanceId, Guid sessionId)
    {
        lock (_lock) return _instances.TryGetValue(instanceId, out var entry) && entry.Produced.Contains(sessionId);
    }

    public bool Produced(Guid instanceId, Guid sessionId, long q)
    {
        lock (_lock)
            return _instances.TryGetValue(instanceId, out var entry) && entry.Produced.Contains(sessionId) &&
                   (!entry.Holes.TryGetValue(sessionId, out var hole) || q < hole);
    }

    public void ReportHole(Guid instanceId, Guid sessionId, long fromQ)
    {
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry) || !entry.Produced.Contains(sessionId)) return;
            entry.Holes[sessionId] = Math.Min(fromQ, entry.Holes.GetValueOrDefault(sessionId, long.MaxValue));
        }
    }

    public void Forget(Guid instanceId)
    {
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry)) return;
            var windowed = entry.Window?.SessionId;
            var kept = entry.Order.Where(session => entry.Live.ContainsKey(session) || session == windowed).ToList();
            entry.Produced.Clear();
            entry.Order.Clear();
            foreach (var session in entry.Holes.Keys.Where(session => !kept.Contains(session)).ToList()) entry.Holes.Remove(session);
            foreach (var session in kept)
            {
                entry.Produced.Add(session);
                entry.Order.AddLast(session);
            }

            RemoveIfSpentLocked(instanceId, entry);
        }
    }

    public async Task WhenOldLoopsExitedAsync(Guid instanceId, Guid except, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry) || !HasOtherLive(entry, except)) return;
            waiter = new Waiter(except);
            entry.Waiters.Add(waiter);
        }

        await using var registration = ct.Register(() => waiter.Completion.TrySetCanceled(ct)).ConfigureAwait(false);
        try
        {
            await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (_instances.TryGetValue(instanceId, out var entry)) DropWaiterLocked(instanceId, entry, waiter);
            }
        }
    }

    internal void BindWindow(ObservationDrainWindow window, Guid instanceId, StreamId openId)
    {
        lock (_lock)
        {
            if (_instances.TryGetValue(instanceId, out var entry) && ReferenceEquals(entry.Window, window)) window.Bound = openId;
        }
    }

    internal void CloseWindow(ObservationDrainWindow window, Guid instanceId)
    {
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry) || !ReferenceEquals(entry.Window, window)) return;
            entry.Window = null;
            RemoveIfSpentLocked(instanceId, entry);
        }
    }

    private void Leave(Guid instanceId, Guid sessionId)
    {
        List<Waiter>? ready = null;
        lock (_lock)
        {
            if (!_instances.TryGetValue(instanceId, out var entry)) return;
            if (entry.Live.TryGetValue(sessionId, out var held))
            {
                if (held > 1) entry.Live[sessionId] = held - 1;
                else
                {
                    entry.Live.Remove(sessionId);
                    entry.Completeness.Remove(sessionId);
                }
            }

            entry.TouchedAt = time.GetUtcNow();
            for (var i = entry.Waiters.Count - 1; i >= 0; i--)
            {
                if (HasOtherLive(entry, entry.Waiters[i].Except)) continue;
                (ready ??= []).Add(entry.Waiters[i]);
                entry.Waiters.RemoveAt(i);
            }

            RemoveIfSpentLocked(instanceId, entry);
        }

        if (ready is null) return;
        foreach (var waiter in ready) waiter.Completion.TrySetResult();
    }

    private void DropWaiterLocked(Guid instanceId, Entry entry, Waiter waiter)
    {
        entry.Waiters.Remove(waiter);
        RemoveIfSpentLocked(instanceId, entry);
    }

    private void RemoveIfSpentLocked(Guid instanceId, Entry entry)
    {
        if (entry.Live.Count == 0 && entry.Waiters.Count == 0 && entry.Produced.Count == 0 && entry.Window is null)
            _instances.Remove(instanceId);
    }

    private void SweepDormantLocked()
    {
        var cutoff = time.GetUtcNow() - DormantAfter;
        List<Guid>? dormant = null;
        foreach (var (instanceId, entry) in _instances)
            if (entry.Live.Count == 0 && entry.Waiters.Count == 0 && entry.Window is null && entry.TouchedAt <= cutoff)
                (dormant ??= []).Add(instanceId);
        if (dormant is null) return;
        foreach (var instanceId in dormant) _instances.Remove(instanceId);
    }

    private static LinkedListNode<Guid>? OldestEnded(Entry entry)
    {
        for (var node = entry.Order.First; node is not null; node = node.Next)
            if (!entry.Live.ContainsKey(node.Value))
                return node;
        return null;
    }

    private static bool HasOtherLive(Entry entry, Guid except) => entry.Live.Keys.Any(session => session != except);

    private sealed class Entry
    {
        public Dictionary<Guid, int> Live { get; } = [];
        public Dictionary<Guid, Vouch> Completeness { get; } = [];
        public HashSet<Guid> Produced { get; } = [];
        public Dictionary<Guid, long> Holes { get; } = [];
        public LinkedList<Guid> Order { get; } = new();
        public List<Waiter> Waiters { get; } = [];
        public ObservationDrainWindow? Window { get; set; }
        public DateTimeOffset TouchedAt { get; set; }
    }

    private sealed record Vouch(long Seq, Func<ObservationOwnerReport> Report);

    private sealed class Waiter(Guid except)
    {
        public Guid Except { get; } = except;

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(ObservationLocalSessions owner, Guid instanceId, Guid sessionId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Leave(instanceId, sessionId);
        }
    }
}
