namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class RollMemory
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = new();

    public Entry Scope(Guid intentId, Guid turnId, DateTimeOffset? retriedAtUtc, CancellationToken tenure)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(intentId, out var kept)
                && kept.Tenure.Equals(tenure) && kept.TurnId == turnId && kept.RetriedAtUtc == retriedAtUtc)
            {
                return kept;
            }

            var fresh = new Entry(turnId, retriedAtUtc, tenure);
            _entries[intentId] = fresh;
            return fresh;
        }
    }

    public void Forget(Guid intentId)
    {
        lock (_gate)
        {
            _entries.Remove(intentId);
        }
    }

    public sealed class Entry
    {
        private readonly Dictionary<string, DateTimeOffset> _firstSent = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> _lastSent = new(StringComparer.Ordinal);
        private readonly Dictionary<(string ReplicaId, Guid Incarnation), long> _askMarks = new();

        internal Entry(Guid turnId, DateTimeOffset? retriedAtUtc, CancellationToken tenure)
        {
            Tenure = tenure;
            TurnId = turnId;
            RetriedAtUtc = retriedAtUtc;
        }

        internal CancellationToken Tenure { get; }

        internal Guid TurnId { get; }

        internal DateTimeOffset? RetriedAtUtc { get; }

        public IReadOnlyDictionary<string, DateTimeOffset> FirstSent => _firstSent;

        public IReadOnlyDictionary<string, DateTimeOffset> LastSent => _lastSent;

        public IReadOnlyDictionary<(string ReplicaId, Guid Incarnation), long> AskMarks => _askMarks;

        public DateTimeOffset? LastNudge { get; private set; }

        public void MarkSent(string replicaId, DateTimeOffset now)
        {
            _firstSent.TryAdd(replicaId, now);
            _lastSent[replicaId] = now;
        }

        public void MarkAsked(RollFacts facts, DateTimeOffset now)
        {
            foreach (var peer in RollTable.Peers(facts))
            {
                _askMarks.TryAdd((peer.ReplicaId, peer.Incarnation), RollTable.ReportOf(facts, peer)?.Sequence ?? -1);
            }

            LastNudge = now;
        }
    }
}
