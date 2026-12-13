namespace Reeve.Application.ReplicaStatus;

public interface IPoolHostTable
{
    Task<PoolHosts> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed record PoolHost(
    string PoolId,
    string HostReplicaId,
    Guid? HostProcessId,
    Guid PoolReplicaId,
    DateTimeOffset SinceUtc,
    string Build,
    IReadOnlyList<HostedInstanceStatus> Instances,
    bool FeedSubscribed = false);

public sealed class PoolHosts
{
    private readonly IReadOnlyDictionary<string, PoolHost> hosts;

    private PoolHosts(bool known, IReadOnlyDictionary<string, PoolHost> hosts)
    {
        Known = known;
        this.hosts = hosts;
    }

    public static PoolHosts NotKnown { get; } = new(false, new Dictionary<string, PoolHost>(StringComparer.Ordinal));

    public bool Known { get; }

    public IReadOnlyCollection<PoolHost> All => hosts.Values.ToArray();

    public static PoolHosts Of(IEnumerable<PoolHost> hosts) =>
        new(true, hosts.ToDictionary(host => host.PoolId, StringComparer.Ordinal));

    public PoolHost? HostOf(string poolId) => hosts.GetValueOrDefault(poolId);
}
