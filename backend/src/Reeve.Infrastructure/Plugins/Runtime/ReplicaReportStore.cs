namespace Reeve.Infrastructure.Plugins.Runtime;

public enum SafeModeCause
{
    Off,
    Manual,
    AutoAfterBootFailures,
}

public sealed record ReplicaTypeReport(
    string ReplicaId,
    string PluginTypeId,
    Guid Incarnation,
    long Sequence,
    ReplicaTypeState State,
    string? Version,
    SafeModeCause SafeMode,
    IReadOnlyList<FaultOccurrences> Occurrences)
{
    public BlockSwapOutcome? Blocks { get; init; }

    public AlertSubscriberSwapOutcome? AlertSubscribers { get; init; }

    public BlockRetirementReport? Retirement { get; init; }
}

public sealed record BlockRetirementReport(BlockRetirementResult Result, int RunCount, string? Reason)
{
    public IReadOnlyCollection<string> BlockTypeIds { get; init; } = [];

    public static BlockRetirementReport Of(BlockRetirementOutcome outcome) =>
        new(outcome.Result, outcome.Runs.Count, outcome.Reason) { BlockTypeIds = outcome.BlockTypeIds };
}

public sealed class ReplicaReportStore
{
    private const int LivesKept = 4;
    private const int LivenessWindowsBeforeForgotten = 2;

    private readonly TimeProvider _time;
    private readonly System.Threading.Lock _gate = new();
    private readonly Dictionary<(string ReplicaId, string PluginTypeId), List<ReplicaTypeReport>> _reports = new();
    private readonly Dictionary<string, DateTimeOffset> _absentSince = new(StringComparer.Ordinal);

    public ReplicaReportStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    internal int TrackedKeyCount
    {
        get { lock (_gate) return _reports.Count; }
    }

    public bool Accept(ReplicaTypeReport report)
    {
        lock (_gate)
        {
            var key = (report.ReplicaId, report.PluginTypeId.ToLowerInvariant());
            if (!_reports.TryGetValue(key, out var lives))
            {
                lives = new List<ReplicaTypeReport>();
                _reports[key] = lives;
            }

            var index = lives.FindIndex(r => r.Incarnation == report.Incarnation);
            if (index >= 0)
            {
                if (report.Sequence <= lives[index].Sequence)
                {
                    return false;
                }

                lives.RemoveAt(index);
                lives.Add(report);
                return true;
            }

            lives.Add(report);
            if (lives.Count > LivesKept)
            {
                lives.RemoveAt(0);
            }

            return true;
        }
    }

    public ReplicaTypeReport? Read(string replicaId, string pluginTypeId, Guid censusIncarnation)
    {
        lock (_gate)
        {
            return _reports.TryGetValue((replicaId, pluginTypeId.ToLowerInvariant()), out var lives)
                ? lives.Find(r => r.Incarnation == censusIncarnation)
                : null;
        }
    }

    public void Retain(IReadOnlyCollection<string> liveReplicaIds, TimeSpan liveness)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var live = new HashSet<string>(liveReplicaIds, StringComparer.Ordinal);
            var absent = _reports.Keys.Select(k => k.ReplicaId).Where(id => !live.Contains(id)).ToHashSet(StringComparer.Ordinal);
            foreach (var replicaId in _absentSince.Keys.Where(id => !absent.Contains(id)).ToArray())
            {
                _absentSince.Remove(replicaId);
            }

            foreach (var replicaId in absent)
            {
                if (!_absentSince.TryGetValue(replicaId, out var since))
                {
                    _absentSince[replicaId] = now;
                    continue;
                }

                if (now - since < liveness * LivenessWindowsBeforeForgotten)
                {
                    continue;
                }

                _absentSince.Remove(replicaId);
                foreach (var key in _reports.Keys.Where(k => k.ReplicaId == replicaId).ToArray())
                {
                    _reports.Remove(key);
                }
            }
        }
    }
}
