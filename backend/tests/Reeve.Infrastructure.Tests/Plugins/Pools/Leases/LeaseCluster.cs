using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class LeaseCluster : IAsyncDisposable
{
    public const string PluginTypeId = "pool-lease-fixture";
    public const string Resource = "bridge-1";

    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly Lock gate = new();
    private readonly List<LeaseReplica> replicas = [];

    public LeaseCluster()
    {
        Slots = new FakeSlots(Time);
        Observed = new ObservedSlots(Slots, ExitedProcessIds);
    }

    public ObservedTimeProvider Time { get; } = new();

    public FakeSlots Slots { get; }

    public ObservedSlots Observed { get; }

    public IReadOnlyList<LeaseReplica> Replicas
    {
        get
        {
            lock (gate)
            {
                return [.. replicas];
            }
        }
    }

    public async Task<LeaseReplica> AddReplicaAsync(string name)
    {
        var replica = new LeaseReplica(this, name);
        lock (gate)
        {
            replicas.Add(replica);
        }

        await replica.StartAsync();
        return replica;
    }

    public LeaseReplica Find(string name) => Replicas.Single(replica => replica.Name == name);

    public Task AdvanceAsync(TimeSpan by) => Task.Run(() => Time.Advance(by)).GuardedAsync($"the fake clock to advance by {by}");

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in Replicas.Reverse())
        {
            await replica.DisposeAsync();
        }
    }

    private IReadOnlyCollection<int> ExitedProcessIds() =>
        Replicas.SelectMany(replica => replica.Launcher.Launched).Where(process => process.Exited.IsCompleted).Select(process => process.ProcessId).ToList();
}
