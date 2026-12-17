namespace Reeve.Infrastructure.OrleansStore;

public static class OrleansStoreDecision
{
    public static OrleansStoreAction Decide(StoreVersion? found, StoreVersion expected, bool otherMembersLive) =>
        (found, otherMembersLive) switch
        {
            (null, _) => new OrleansStoreAction.Install(),
            ({ } version, _) when version == expected => new OrleansStoreAction.Keep(),
            (_, true) => new OrleansStoreAction.Refuse(
                $"The Orleans store is at version '{found}' and this build needs '{expected}', while other replicas are running: "
                + "the Orleans store changes in this build; take the full stop (stop every replica, then start this build)."),
            _ => new OrleansStoreAction.Recreate(),
        };
}
