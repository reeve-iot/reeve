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
            if (!reports.TryGetValue(replica, out var report))
            {
                blockers.Add($"Replica {replica} has no status report yet");
                continue;
            }

            if (report.DeclaredSnapshots is not { } snapshots)
            {
                blockers.Add($"Replica {replica} has not reported its declarations");
                continue;
            }

            if (snapshots.FirstOrDefault(item => string.Equals(item.Feature, feature, StringComparison.Ordinal)) is not { } status)
            {
                blockers.Add($"Replica {replica} does not declare {feature}");
                continue;
            }

            if (status.Error is not null)
            {
                blockers.Add($"Replica {replica} cannot use its declaration: {status.Error}");
                continue;
            }

            if (status.UnresolvedReferences.Count > 0)
            {
                var references = status.UnresolvedReferences.Select(item => $"{item.Field} ({item.Reference})").ToArray();
                blockers.Add($"Replica {replica} cannot resolve {ManagedSections.Summarise(references)}");
                continue;
            }

            if (status.Sha is null)
            {
                blockers.Add($"Replica {replica} has no declaration");
                continue;
            }

            declared[replica] = status.Sha;
        }

        if (blockers.Count > 0) return new AppliedSnapshotAgreementResult(null, ManagedSections.Summarise(blockers));

        var distinct = declared.Values.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 1) return new AppliedSnapshotAgreementResult(distinct[0], null);

        var groups = declared.GroupBy(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal)
            .Select(group => $"{string.Join(", ", group)} on {group.Key[..Math.Min(ShaPrefix, group.Key.Length)]}");
        return new AppliedSnapshotAgreementResult(null, $"The replicas declare different configurations: {string.Join("; ", groups)}");
    }
}
