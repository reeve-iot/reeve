using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Runtime;

public sealed class OccurrenceLog(string replicaId, Guid incarnation, ISystemClock clock)
{
    private readonly System.Threading.Lock _gate = new();
    private readonly Dictionary<OccurrenceKey, FaultOccurrences> _byKey = new();
    private readonly HashSet<OccurrenceKey> _stretchEnded = new();
    private long _sequence;
    private bool _frozen;

    public FaultOccurrences? Record(string pluginTypeId, FaultSubject subject, string? version, string reason) =>
        Record(pluginTypeId, subject, version, reason, skipRepeatedReason: false);

    public FaultOccurrences? RecordUnlessRepeated(string pluginTypeId, FaultSubject subject, string? version, string reason) =>
        Record(pluginTypeId, subject, version, reason, skipRepeatedReason: true);

    private FaultOccurrences? Record(string pluginTypeId, FaultSubject subject, string? version, string reason, bool skipRepeatedReason)
    {
        lock (_gate)
        {
            if (_frozen)
            {
                return null;
            }

            var key = new OccurrenceKey(replicaId, incarnation, subject, version);
            if (skipRepeatedReason && !_stretchEnded.Contains(key) && _byKey.TryGetValue(key, out var latest) && string.Equals(latest.LatestReason, reason, StringComparison.Ordinal))
            {
                return null;
            }

            var sequence = ++_sequence;
            var now = clock.UtcNow;
            var entry = _byKey.TryGetValue(key, out var prior)
                ? prior with { LatestSequence = sequence, Count = prior.Count + 1, LatestReason = reason, LatestAtUtc = now }
                : new FaultOccurrences(key, pluginTypeId, sequence, sequence, 1, reason, now);
            _byKey[key] = entry;
            _stretchEnded.Remove(key);
            return entry;
        }
    }

    public void EndStretch(FaultSubject subject)
    {
        lock (_gate)
        {
            foreach (var key in _byKey.Keys)
            {
                if (key.Subject == subject)
                {
                    _stretchEnded.Add(key);
                }
            }
        }
    }

    public IReadOnlyList<FaultOccurrences> ForType(string pluginTypeId)
    {
        lock (_gate)
        {
            return _byKey.Values
                .Where(o => string.Equals(o.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(o => o.FirstSequence)
                .ToList();
        }
    }

    public void Freeze()
    {
        lock (_gate)
        {
            _frozen = true;
        }
    }
}

public static class Acknowledgement
{
    public static bool IsUnacknowledged(FaultOccurrences occurrence, IReadOnlyDictionary<OccurrenceKey, long> acknowledged) =>
        !acknowledged.TryGetValue(occurrence.Key, out var seen) || occurrence.LatestSequence > seen;
}
