using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed record AppliedSnapshotAgreementResult(string? Sha, string? Blocker);

internal static class AppliedSnapshotAgreement
{
    private const int ShaPrefix = 12;

    public static AppliedSnapshotAgreementResult Evaluate(
        string feature, IReadOnlyCollection<string> running, IReadOnlyDictionary<string, ReplicaStatusReport> reports)
    {
        if (running.Count == 0) return new AppliedSnapshotAgreementResult(null, "No replica is running.");

        var blockers = new List<string>();
        var declared = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var replica in running.Order(StringComparer.Ordinal))
        {
            var (blocker, sha) = Declaration(replica, feature, reports);
            if (blocker is not null)
            {
                blockers.Add(blocker);
                continue;
            }

            declared[replica] = sha!;
        }

        if (blockers.Count > 0) return new AppliedSnapshotAgreementResult(null, ManagedSections.Summarise(blockers));

        var distinct = declared.Values.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 1) return new AppliedSnapshotAgreementResult(distinct[0], null);

        var groups = declared.GroupBy(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal)
            .Select(group => $"{string.Join(", ", group)} on {group.Key[..Math.Min(ShaPrefix, group.Key.Length)]}");
        return new AppliedSnapshotAgreementResult(null, $"The replicas declare different configurations: {string.Join("; ", groups)}");
    }

    private static (string? Blocker, string? Sha) Declaration(
        string replica, string feature, IReadOnlyDictionary<string, ReplicaStatusReport> reports)
    {
        if (!reports.TryGetValue(replica, out var report))
            return ($"Replica {replica} has no status report yet", null);

        if (report.DeclaredSnapshots is not { } snapshots)
            return ($"Replica {replica} has not reported its declarations", null);

        if (snapshots.FirstOrDefault(item => string.Equals(item.Feature, feature, StringComparison.Ordinal)) is not { } status)
            return ($"Replica {replica} does not declare {feature}", null);

        if (status.Error is not null)
            return ($"Replica {replica} cannot use its declaration: {status.Error}", null);

        if (status.UnresolvedReferences.Count > 0)
        {
            var references = status.UnresolvedReferences.Select(item => $"{item.Field} ({item.Reference})").ToArray();
            return ($"Replica {replica} cannot resolve {ManagedSections.Summarise(references)}", null);
        }

        if (status.Sha is null)
            return ($"Replica {replica} has no declaration", null);

        return (null, status.Sha);
    }
}
