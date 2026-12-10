using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using NSubstitute;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class LeaseRig : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly PoolSessionOptions QuietSession = new()
    {
        HeartbeatInterval = TimeSpan.FromHours(1),
        LivenessTimeout = TimeSpan.FromHours(3),
    };

    private readonly object gate = new();
    private readonly List<LeaseLostNotice> notices = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> noticeWaiters = [];
    private readonly GatedPoolCaller gated;
    private Func<LeaseLostNotice, CancellationToken, Task> noticeHandler = (_, _) => Task.CompletedTask;

    private LeaseRig(ClusterMutexOptions? mutexOptions, Action<PoolSession>? configure)
    {
        Time = new ObservedTimeProvider();
        Pair = new SessionPair(QuietSession, Time);
        gated = new GatedPoolCaller(Pair.A, Time);
        Calls = new RecordingPoolCaller(gated);
        Replicas = new LeaseReplicas(Calls);
        Logger = new Plugins.RecordingLogger<PooledLeases>();
        Mutex = mutexOptions ?? new ClusterMutexOptions();
        Lifetime = new FakeHostLifetime();
        Leases = new PooledLeases(new PoolCalls(() => Replicas, TestPoolLaunches.Child()), Options.Create(Mutex), Time, Logger, Lifetime);
        Pair.B.Handle(
            LeaseTargets.Lost,
            PoolLeaseJson.Default.LeaseLostNotice,
            PoolProtocolJson.Default.PoolEmpty,
            async (notice, _, cancellationToken) =>
            {
                Record(notice);
                await noticeHandler(notice, cancellationToken);
                return new PoolEmpty();
            });
        configure?.Invoke(Pair.B);
    }

    public ObservedTimeProvider Time { get; }

    public SessionPair Pair { get; }

    public RecordingPoolCaller Calls { get; }

    public LeaseReplicas Replicas { get; }

    public Plugins.RecordingLogger<PooledLeases> Logger { get; }

    public ClusterMutexOptions Mutex { get; }

    public FakeHostLifetime Lifetime { get; }

    public PooledLeases Leases { get; }

    public IReadOnlyList<LeaseLostNotice> Notices
    {
        get
        {
            lock (gate)
            {
                return [.. notices];
            }
        }
    }

    public static async Task<LeaseRig> StartAsync(ClusterMutexOptions? mutexOptions = null, Action<PoolSession>? configure = null)
    {
        var rig = new LeaseRig(mutexOptions, configure);
        await rig.Pair.StartAsync();
        return rig;
    }

    public Task LoseAsync(params FakeTimedLease[] leases) => LoseAsync(1, leases);

    public async Task LoseAsync(int windows, params FakeTimedLease[] leases)
    {
        var created = Time.CreatedCount(PooledLeaseLimits.LossBatchWindow);
        foreach (var lease in leases)
        {
            lease.Lose();
        }

        await Time.WaitForTimerAsync(PooledLeaseLimits.LossBatchWindow, created + windows);
        Time.Advance(PooledLeaseLimits.LossBatchWindow);
    }

    public void OnNotice(Func<LeaseLostNotice, CancellationToken, Task> handler) => noticeHandler = handler;

    public Task WhenNoticedAsync(int count = 1)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (notices.Count >= count)
            {
                return Task.CompletedTask;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            noticeWaiters.Add((count, signal));
        }

        return signal.Task.WaitAsync(Guard);
    }

    public PooledBinding NewBinding(IPluginConnectionOwnership? ownership, PoolReplicaId? replicaId = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);
        return new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replicaId ?? Replicas.ReplicaId, host);
    }

    public async Task<LeaseAcquireResponse> AcquireAsync(PooledBinding binding, string resourceId = "bridge-1", CancellationToken cancellationToken = default) =>
        await Leases.AcquireAsync(binding, resourceId, cancellationToken).WaitAsync(Guard, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Pair.DisposeAsync();
        gated.Dispose();
        Replicas.Dispose();
        Lifetime.Dispose();
    }

    private void Record(LeaseLostNotice notice)
    {
        lock (gate)
        {
            notices.Add(notice);
            foreach (var waiter in noticeWaiters.Where(waiter => notices.Count >= waiter.Count).ToList())
            {
                noticeWaiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }
    }
}
