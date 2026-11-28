using Reeve.Application.Abstractions;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Ask;

public static class ReplicaRelayOutcomes
{
    public static ReplicaRelayOutcome? BeforeRoster(ReplicaProcess local, ReplicaProcess target) =>
        string.Equals(target.ReplicaId, local.ReplicaId, StringComparison.Ordinal) ? new ReplicaRelayOutcome.TargetGone() : null;

    public static ReplicaRelayOutcome? FromRoster(ClusterStatusRead? roster, string targetReplicaId)
    {
        if (roster is null)
            return new ReplicaRelayOutcome.NotTaken();
        return ReplicaRunning.IsRunning(roster, targetReplicaId) ? null : new ReplicaRelayOutcome.TargetGone();
    }

    public static ReplicaRelayOutcome FromAsk(AskResult result, ReplicaRelayAnswer? answer) => result.Outcome switch
    {
        AskOutcome.Answered when result.Error is not null || answer is null => new ReplicaRelayOutcome.Failed(),
        AskOutcome.Answered => answer.Status switch
        {
            ReplicaRelayStatus.Ok => new ReplicaRelayOutcome.Answered(answer.Body ?? string.Empty),
            ReplicaRelayStatus.Gone => new ReplicaRelayOutcome.TargetGone(),
            ReplicaRelayStatus.Busy => new ReplicaRelayOutcome.NotTaken(),
            _ => new ReplicaRelayOutcome.Failed(),
        },
        AskOutcome.TakenUnanswered or AskOutcome.OwnerLost => new ReplicaRelayOutcome.NoAnswer(),
        _ => new ReplicaRelayOutcome.NotTaken(),
    };
}
