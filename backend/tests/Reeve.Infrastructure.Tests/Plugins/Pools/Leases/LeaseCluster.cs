using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class LeaseCluster : IAsyncDisposable
{
    public const string PluginTypeId = "pool-lease-fixture";
    public const string Resource = "bridge-1";

    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan RenewInterval = new ClusterMutexOptions().RenewInterval;

    public static readonly TimeSpan TimeToLive = new ClusterMutexOptions().TimeToLive;

    private readonly Lock gate = new();
    private readonly List<LeaseReplica> replicas = [];

    public LeaseCluster()
    {
        Slots = new FakeSlots(Time);
        Observed = new ObservedSlots(Slots, ExitedProcessIds, Time);
        Steps = new ClockSteps(RenewInterval, AfterStepAsync);
    }

    public ObservedTimeProvider Time { get; } = new();

    public FakeSlots Slots { get; }

    public ObservedSlots Observed { get; }

    public ClockSteps Steps { get; }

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

    public async Task<LeaseReplica> AddReplicaAsync(
        string name, Action<IServiceCollection>? replace = null, bool captureCreates = false, PoolTransport transport = PoolTransport.WebSocket)
    {
        var replica = new LeaseReplica(this, name, replace, captureCreates, transport);
        lock (gate)
        {
            replicas.Add(replica);
        }

        await replica.StartAsync();
        return replica;
    }

    public LeaseReplica Find(string name) => Replicas.Single(replica => replica.Name == name);

    public Task AdvanceAsync(TimeSpan by) => Task.Run(() => Time.Advance(by)).GuardedAsync($"the fake clock to advance by {by}");

    public Task PassAsync(TimeSpan by) => Steps.PassAsync(Time, by);

    public ValueTask DisposeAsync() => LeaseCleanup.RunAllAsync([.. Replicas.Reverse().Select<LeaseReplica, Func<ValueTask>>(replica => replica.DisposeAsync)]);

    private async Task AfterStepAsync()
    {
        foreach (var replica in Replicas)
        {
            await replica.Container.EveryPublishedSessionAnswersAsync();
        }

        var now = Time.GetUtcNow();
        foreach (var (key, acquiredAt) in Observed.Held())
        {
            var due = (int)((now - acquiredAt) / RenewInterval);
            if (due > 0)
            {
                await Observed.WhenRenewedOrReleasedAsync(key, due);
            }
        }
    }

    private IReadOnlyCollection<int> ExitedProcessIds() =>
        [
            .. Replicas.SelectMany(replica => replica.Launcher.Launched).Where(process => process.Exited.IsCompleted).Select(process => process.ProcessId),
            .. Replicas.SelectMany(replica => replica.Container.ConnectedProcesses).Where(process => process.ExitObserved).Select(process => process.ProcessId),
        ];
}
