using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class PooledCluster : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Step = new ClusterMutexOptions().RenewInterval;

    private readonly Lock gate = new();
    private readonly List<PooledReplica> replicas = [];

    public PooledCluster()
    {
        Steps = new ClockSteps(Step, AfterStepAsync);
    }

    public ObservedTimeProvider Time { get; } = new();

    public ClockSteps Steps { get; }

    public IReadOnlyList<PooledReplica> Replicas
    {
        get
        {
            lock (gate)
            {
                return [.. replicas];
            }
        }
    }

    public async Task<PooledReplica> AddReplicaAsync(string name, Action<IServiceCollection>? replace = null, bool captureCreates = false)
    {
        var replica = new PooledReplica(this, name, replace, captureCreates);
        lock (gate)
        {
            replicas.Add(replica);
        }

        await replica.StartAsync();
        return replica;
    }

    public Task PassAsync(TimeSpan by) => Steps.PassAsync(Time, by);

    public ValueTask DisposeAsync() => RigCleanup.RunAllAsync([.. Replicas.Reverse().Select<PooledReplica, Func<ValueTask>>(replica => replica.DisposeAsync)]);

    private async Task AfterStepAsync()
    {
        foreach (var replica in Replicas)
        {
            await replica.Container.EveryPublishedSessionAnswersAsync();
        }
    }
}
