namespace Reeve.Application.ReplicaStatus;

public sealed record ConnectingPoolFact(string PoolId, DateTimeOffset? CreatedAtUtc, int RequiredProcesses, int WaitingInstances);

public sealed record PoolAlertFacts(
    IReadOnlyList<ConnectingPoolFact> ConnectingPools,
    IReadOnlySet<string> HostedHere,
    DateTimeOffset? ReaderStartedAtUtc,
    TimeSpan FirstDialWindow);

public interface IPoolAlertFacts
{
    Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken);
}

public sealed record AwayPool(string PoolId, int RequiredProcesses, int WaitingInstances);

public static class ClusterPoolAbsence
{
    public const string NoHostText = "no replica hosts it now";

    public static IReadOnlyList<AwayPool> Of(PoolAlertFacts facts, ReplicaRoster roster, DateTimeOffset now)
    {
        if (!roster.Clustered || facts.ReaderStartedAtUtc is not { } readerStartedAt)
        {
            return [];
        }

        var hosted = new HashSet<string>(facts.HostedHere, StringComparer.Ordinal);
        foreach (var host in roster.CountedHosts())
        {
            hosted.UnionWith(host.Pools.Select(pool => pool.PoolId));
        }

        return [.. facts.ConnectingPools
            .Where(pool => !hosted.Contains(pool.PoolId)
                && now - Later(readerStartedAt, pool.CreatedAtUtc) >= facts.FirstDialWindow)
            .OrderBy(pool => pool.PoolId, StringComparer.Ordinal)
            .Select(pool => new AwayPool(pool.PoolId, pool.RequiredProcesses, pool.WaitingInstances))];
    }

    private static DateTimeOffset Later(DateTimeOffset readerStartedAt, DateTimeOffset? createdAt) =>
        createdAt is { } created && created > readerStartedAt ? created : readerStartedAt;
}
