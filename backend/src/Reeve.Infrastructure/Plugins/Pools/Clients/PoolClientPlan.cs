namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record HeldClient(string Fingerprint, DateTimeOffset NotAfter, DateTimeOffset AuthorityNotAfter, bool Usable)
{
    public bool Renewable(DateTimeOffset now, TimeSpan renewBefore) => NotAfter - now < renewBefore && NotAfter < AuthorityNotAfter;

    public bool EndsWithAuthority(DateTimeOffset now, TimeSpan renewBefore) => NotAfter - now < renewBefore && NotAfter >= AuthorityNotAfter;
}

public abstract record PoolClientStep
{
    private PoolClientStep()
    {
    }

    public sealed record Create(string PoolId, string Fingerprint) : PoolClientStep;

    public sealed record Remove(string PoolId) : PoolClientStep;
}

public static class PoolClientPlan
{
    public static IReadOnlyList<PoolClientStep> Of(IReadOnlyDictionary<string, string> wanted, IReadOnlyDictionary<string, HeldClient> held, DateTimeOffset now, TimeSpan renewBefore) =>
    [
        .. held.Keys.Where(poolId => !wanted.ContainsKey(poolId)).Order(StringComparer.Ordinal).Select(poolId => new PoolClientStep.Remove(poolId)),
        .. wanted.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Where(pair => NeedsClient(pair.Value, held.GetValueOrDefault(pair.Key), now, renewBefore))
            .Select(pair => new PoolClientStep.Create(pair.Key, pair.Value)),
    ];

    private static bool NeedsClient(string fingerprint, HeldClient? held, DateTimeOffset now, TimeSpan renewBefore) =>
        held is null || !held.Usable || held.Fingerprint != fingerprint || held.Renewable(now, renewBefore);
}
