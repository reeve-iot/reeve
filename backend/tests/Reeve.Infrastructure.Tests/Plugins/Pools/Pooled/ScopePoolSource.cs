using Reeve.Tests.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Tests.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal enum ScopeSource
{
    Launched,
    Connecting,
}

internal sealed class PoolConnection(string poolId, FakePoolProcess process, FakePool pool, PoolReplica replica, Task accept)
{
    public string PoolId => poolId;

    public FakePoolProcess Process => process;

    public FakePool Pool => pool;

    public PoolReplica Replica => replica;

    public Task Accept => accept;

    public Task<DateTimeOffset>? Loss { get; set; }
}

internal abstract class ScopePoolSource : IAsyncDisposable
{
    public abstract ObservedTimeProvider Time { get; }

    public abstract PoolReplicaDirectory Directory { get; }

    public abstract Task StartAsync();

    public abstract Task<PoolConnection> PublishAsync(int launchNumber, Action<PoolSession> register);

    public abstract ValueTask DisposeAsync();
}

internal sealed class LaunchedScopePool(IPoolHostEndpoints[] endpoints) : ScopePoolSource
{
    private readonly SupervisorRig supervisor = new(ScopeRig.SessionHeartbeatSeconds, null, endpoints);

    public override ObservedTimeProvider Time => supervisor.Time;

    public override PoolReplicaDirectory Directory => supervisor.Replicas;

    public override Task StartAsync() => supervisor.StartAsync();

    public override async Task<PoolConnection> PublishAsync(int launchNumber, Action<PoolSession> register)
    {
        var (process, pool, replica) = await supervisor.PublishAsync(launchNumber, register);
        return new PoolConnection(PoolIds.Default, process, pool, replica, Task.CompletedTask);
    }

    public override ValueTask DisposeAsync() => supervisor.DisposeAsync();
}

internal sealed class ConnectingScopePool : ScopePoolSource
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Step = TimeSpan.FromSeconds(ScopeRig.SessionHeartbeatSeconds);

    private readonly ILoggerFactory loggers;
    private readonly PoolMetrics metrics = new();
    private readonly List<PoolConnection> connections = [];
    private readonly object gate = new();

    public ConnectingScopePool(IPoolHostEndpoints[] endpoints, IHostApplicationLifetime lifetime)
    {
        loggers = LoggerFactory.Create(builder => builder.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Time = new ObservedTimeProvider();
        Slots = new FakeSlots(Time);
        var pools = new PluginPoolsOptions
        {
            HeartbeatSeconds = ScopeRig.SessionHeartbeatSeconds,
            Default = new DefaultPoolOptions { Launch = DefaultPoolLaunch.None },
        };
        Directory = new PoolReplicaDirectory(loggers.CreateLogger<PoolReplicaDirectory>(), Time);
        Sessions = new ExternalPoolSessions(
            new PoolSessionHost(Directory, endpoints, Time, loggers),
            Directory,
            metrics,
            lifetime,
            Time,
            loggers.CreateLogger<ExternalPoolSessions>(),
            Options.Create(pools),
            TestHostSlots.Over(Slots, Time, pools, loggers));
    }

    public RecordingLoggerProvider Logs { get; } = new();

    public FakeSlots Slots { get; }

    public override ObservedTimeProvider Time { get; }

    public override PoolReplicaDirectory Directory { get; }

    public ExternalPoolSessions Sessions { get; }

    public override Task StartAsync() => Sessions.StartAsync(CancellationToken.None);

    public override Task<PoolConnection> PublishAsync(int launchNumber, Action<PoolSession> register) =>
        ConnectAsync(PoolIds.Default, register);

    public async Task<PoolConnection> ConnectAsync(string poolId, Action<PoolSession> register)
    {
        var replicaId = PoolReplicaId.New();
        var process = new FakePoolProcess(new PoolLaunchRequest(poolId, replicaId, "Reeve.PluginHost.dll"), _ => { }, Environment.ProcessId);
        var accept = Sessions.AcceptAsync(poolId, TestPoolTokenHashes.Hash, Sessions.CloseStamp(poolId), new DuplexStream(process.FromPool, process.ToPool), CancellationToken.None, TestPoolTokenHashes.Current);
        _ = CloseServerSideWhenDoneAsync(accept, process);
        var connecting = FakePool.ConnectAsync(process, replicaId.Value, poolId, register: register);
        try
        {
            if (await Task.WhenAny(accept, connecting).WaitAsync(HangGuard) == accept && accept.IsFaulted)
            {
                await accept;
            }
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"Waited {HangGuard.TotalSeconds:0} s for pool '{poolId}' to receive the answer to its hello.", timeout);
        }

        var pool = await GracePass.Within(connecting, $"pool '{poolId}' to receive the answer to its hello");
        if (!pool.Ack.Accepted)
        {
            await process.DisposeAsync();
            throw new InvalidOperationException($"The sessions refused pool '{poolId}' with '{pool.Ack.Refusal}'; a pool that connects inside the grace of the previous one is refused, so the grace of the lost pool has to pass first.");
        }

        var replica = await GracePass.Within(Directory.WaitForLocalAsync(poolId, CancellationToken.None), $"pool '{poolId}' to be published");
        var connection = new PoolConnection(poolId, process, pool, replica, accept);
        lock (gate)
        {
            connections.Add(connection);
        }

        return connection;
    }

    private static async Task CloseServerSideWhenDoneAsync(Task accept, FakePoolProcess process)
    {
        try
        {
            await accept;
        }
        catch (Exception)
        {
        }

        await process.ToPool.DisposeAsync();
    }

    public Task LoseAsync(PoolConnection connection)
    {
        if (connection.Loss is not null)
        {
            throw new InvalidOperationException($"Pool '{connection.PoolId}' is already being lost.");
        }

        var loss = SessionEndAsync(connection);
        connection.Loss = loss;
        connection.Process.ClosePoolSide();
        return loss;
    }

    private async Task<DateTimeOffset> SessionEndAsync(PoolConnection connection)
    {
        await GracePass.Within(connection.Accept, $"the session of pool '{connection.PoolId}' to end and its replica to be unpublished");
        if (Directory.TryGetLocal(connection.PoolId) is not null)
        {
            throw new InvalidOperationException($"Pool '{connection.PoolId}' is still published after its session ended.");
        }

        return Time.GetUtcNow();
    }

    public async Task PassGraceAsync(PoolConnection connection)
    {
        var loss = connection.Loss
            ?? throw new InvalidOperationException($"Pool '{connection.PoolId}' was not lost; lose it before the grace passes.");
        var lostAt = await loss;
        var remaining = Sessions.Grace - (Time.GetUtcNow() - lostAt);
        await GracePass.PassAsync(Directory, Time, new ClockSteps(Step, () => GracePass.EveryPublishedSessionAnswersAsync(Directory)), remaining, connection.Replica);
        await GracePass.Within(
            Slots.ReleasedAsync(PoolHostSlots.Key(connection.PoolId), PoolHostSlots.IdOf(TestHostSlots.Backend, connection.Replica.ReplicaId.Value)),
            $"the host slot of pool '{connection.PoolId}' to be released after its grace");
    }

    public override async ValueTask DisposeAsync()
    {
        await Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        PoolConnection[] all;
        lock (gate)
        {
            all = [.. connections];
        }

        foreach (var connection in all)
        {
            if (connection.Loss is { } loss)
            {
                await loss.WaitAsync(HangGuard);
            }

            await connection.Pool.StopAsync().WaitAsync(HangGuard);
            await connection.Process.DisposeAsync().AsTask().WaitAsync(HangGuard);
        }

        Sessions.Dispose();
        metrics.Dispose();
        loggers.Dispose();
    }

}
