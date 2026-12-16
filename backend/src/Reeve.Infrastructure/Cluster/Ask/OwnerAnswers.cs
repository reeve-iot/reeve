using Reeve.Application.Abstractions;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Ask;

public static class OwnerAnswers
{
    public static OwnerAnswer FromAsk(AskResult result, ReplicaRelayAnswer? answer) => result.Outcome switch
    {
        AskOutcome.Answered when result.Error is not null || answer is null => new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.Fault),
        AskOutcome.Answered => answer.Status switch
        {
            ReplicaRelayStatus.Ok => new OwnerAnswer.Ran(answer.Body ?? string.Empty),
            ReplicaRelayStatus.Busy or ReplicaRelayStatus.Gone => new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken),
            _ => new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.Fault),
        },
        AskOutcome.NoOwner => new OwnerAnswer.NotRun(OwnerNotRunReason.NoOwner),
        AskOutcome.TakenUnanswered or AskOutcome.OwnerLost => new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.NoAnswer),
        _ => new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken),
    };
}
