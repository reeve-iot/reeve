namespace Reeve.Infrastructure.OrleansStore;

public static class OrleansStoreDecision
{
    public static OrleansStoreAction Decide(StoreVersion? found, StoreVersion expected) => found switch
    {
        null => OrleansStoreAction.Install,
        { } version when version == expected => OrleansStoreAction.Keep,
        _ => OrleansStoreAction.Recreate,
    };
}
