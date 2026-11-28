namespace Reeve.Infrastructure.Secrets;

public enum SecretRefreshEvent { IntervalTick, ExplicitRequest, RequestReceived, CandidatesReceived, BusReconcile }
public enum SecretRefreshRole { Leader, Peer }
public enum SecretRefreshReadSet { None, DatabaseReferences, HeldCandidates, LocalCache }

public sealed record SecretRefreshAction(
    SecretRefreshReadSet Reads,
    bool RestartsChangedLocalInstances,
    bool PublishesRequest,
    bool PublishesCandidates);

public static class SecretRefreshStateMachine
{
    private static readonly SecretRefreshAction None = new(SecretRefreshReadSet.None, false, false, false);
    private static readonly SecretRefreshAction CacheRefresh = new(SecretRefreshReadSet.LocalCache, true, false, false);

    public static SecretRefreshAction Decide(SecretRefreshEvent refreshEvent, SecretRefreshRole role) =>
        refreshEvent switch
        {
            SecretRefreshEvent.BusReconcile => CacheRefresh,
            SecretRefreshEvent.CandidatesReceived when role == SecretRefreshRole.Peer =>
                new(SecretRefreshReadSet.HeldCandidates, true, false, false),
            SecretRefreshEvent.ExplicitRequest when role == SecretRefreshRole.Peer =>
                new(SecretRefreshReadSet.None, false, true, false),
            SecretRefreshEvent.IntervalTick or SecretRefreshEvent.ExplicitRequest or SecretRefreshEvent.RequestReceived
                when role == SecretRefreshRole.Leader =>
                new(SecretRefreshReadSet.DatabaseReferences, true, false, true),
            _ => None
        };
}
