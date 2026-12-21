using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;

namespace Reeve.Application.ReplicaStatus;

public interface IReplicaRosterReader
{
    Task<ReplicaRoster> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed record ReplicaMember(string ReplicaId, string Version, DateTimeOffset? SeenAtUtc);

public sealed class ReplicaRoster
{
    private ReplicaRoster(string self, IReadOnlyList<ReplicaBootStateRow> bootRows,
        IReadOnlyList<ReplicaMember> members, IReadOnlyDictionary<string, ReplicaStatusReport> reports,
        DateTimeOffset now, TimeSpan window, IReadOnlySet<string>? leaseLive, IReadOnlySet<string>? agreeing,
        IReadOnlySet<string>? departed)
    {
        Self = self;
        LeaseLive = leaseLive ?? new HashSet<string>(StringComparer.Ordinal);
        BootRows = bootRows;
        Members = members;
        Running = members.Select(member => member.ReplicaId).ToHashSet(StringComparer.Ordinal);
        Agreeing = agreeing ?? Running;
        var liveNow = new HashSet<string>(Running, StringComparer.Ordinal) { self };
        LiveNow = liveNow;
        var expected = new HashSet<string>(liveNow, StringComparer.Ordinal);
        Departed = departed ?? new HashSet<string>(StringComparer.Ordinal);
        expected.UnionWith(bootRows
            .Where(row => !Departed.Contains(row.ReplicaId) && LastSeenLive(row) is { } seen && seen >= now - window)
            .Select(row => row.ReplicaId));
        Expected = expected;
        Candidates = LookupIds(self, bootRows).Union(Running, StringComparer.Ordinal).ToArray();
        Reports = reports.Where(pair => Candidates.Contains(pair.Key, StringComparer.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Refusals = bootRows.Select(row => BootRefusal.Latest(row, now)).OfType<ReplicaRefusal>().Where(refusal => !liveNow.Contains(refusal.ReplicaId))
            .ToDictionary(refusal => refusal.ReplicaId, StringComparer.Ordinal);
    }

    public string Self { get; }

    public IReadOnlyList<ReplicaBootStateRow> BootRows { get; }

    public IReadOnlyList<ReplicaMember> Members { get; }

    public IReadOnlySet<string> Running { get; }

    public IReadOnlySet<string> Agreeing { get; }

    public IReadOnlySet<string> LiveNow { get; }

    public IReadOnlySet<string> LeaseLive { get; }

    public IReadOnlySet<string> Departed { get; }

    public IReadOnlySet<string> Expected { get; }

    public IReadOnlyCollection<string> Candidates { get; }

    public IReadOnlyDictionary<string, ReplicaStatusReport> Reports { get; }

    public IReadOnlyDictionary<string, ReplicaRefusal> Refusals { get; }

    public ReplicaRefusal? RefusalOf(string replicaId) => Refusals.GetValueOrDefault(replicaId);

    public IReadOnlyList<string> History => Candidates.Where(id => !Expected.Contains(id)).ToArray();

    public bool IsExpected(string replicaId) => Expected.Contains(replicaId);

    public IReadOnlyList<string> Silent =>
        Expected.Where(id => !Reports.ContainsKey(id)).OrderBy(id => id, StringComparer.Ordinal).ToArray();

    public static DateTimeOffset? LastSeenLive(ReplicaBootStateRow row) => Latest(row.LastSeenLiveUtc, row.LastSuccessfulBootUtc);

    public static DateTimeOffset? LastSeenLive(ReplicaBootStateRow? row, ReplicaMember? member) =>
        Latest(row is null ? null : LastSeenLive(row), member?.SeenAtUtc);

    public static DateTimeOffset? LastActivity(ReplicaBootStateRow row) => Latest(LastSeenLive(row), row.LastFailureUtc);

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) => a is { } x && b is { } y ? (x > y ? x : y) : a ?? b;

    public static IReadOnlyCollection<string> LookupIds(string self, IReadOnlyList<ReplicaBootStateRow> bootRows) =>
        bootRows.Select(row => row.ReplicaId).Append(self).Distinct(StringComparer.Ordinal).ToArray();

    public static ReplicaRoster Compose(string self, IReadOnlyList<ReplicaBootStateRow> bootRows,
        IReadOnlyList<ReplicaMember> members, IReadOnlyDictionary<string, ReplicaStatusReport> reports,
        DateTimeOffset now, TimeSpan window, IReadOnlySet<string>? leaseLive = null,
        IReadOnlySet<string>? agreeing = null, IReadOnlySet<string>? departed = null)
        => new(self, bootRows, members, reports, now, window, leaseLive, agreeing, departed);
}
