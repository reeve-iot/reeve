using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed record AppliedSnapshotFleetEvaluation(string? AgreedSha, string? Blocker, string? PendingSha);

internal sealed record AppliedSnapshotFleetView(AppliedSnapshotHead? Head, ReplicaRoster Roster)
{
    public AppliedSnapshotEvaluatedHead Token => AppliedSnapshotEvaluatedHead.Of(Head);
}

internal static class AppliedSnapshotFleet
{
    public static AppliedSnapshotFleetEvaluation Evaluate(string feature, AppliedSnapshotFleetView view)
    {
        var head = view.Head;
        var running = view.Roster.Agreeing;
        var reports = view.Roster.Reports;
        var leaseLive = view.Roster.LeaseLive;
        var agreement = AppliedSnapshotAgreement.Evaluate(feature, running, reports);
        var blocker = agreement.Blocker;
        var agreed = agreement.Sha;

        if (head?.ReleasedBy is { } releasedBy && !running.Contains(releasedBy, StringComparer.Ordinal) && leaseLive.Contains(releasedBy))
        {
            blocker = $"Replica {releasedBy} stopped declaring {feature} and has not rejoined yet";
            agreed = null;
        }

        var pending = MostDeclared(feature, running, reports, head?.ActiveSha);
        return new AppliedSnapshotFleetEvaluation(agreed, blocker, pending);
    }

    public static string? DeclaredSha(string feature, IReadOnlyCollection<string> running, IReadOnlyDictionary<string, ReplicaStatusReport> reports) =>
        MostDeclared(feature, running, reports, null);

    public static IEnumerable<string> DeclaredFeatures(IReadOnlyCollection<string> running, IReadOnlyDictionary<string, ReplicaStatusReport> reports) =>
        running.Where(reports.ContainsKey)
            .SelectMany(replica => reports[replica].DeclaredSnapshots ?? [])
            .Select(item => item.Feature);

    private static string? MostDeclared(
        string feature, IReadOnlyCollection<string> running, IReadOnlyDictionary<string, ReplicaStatusReport> reports, string? excluded) =>
        DeclaredSnapshotSelection.MostDeclaredByRunning(feature, running, reports, excluded);
}
