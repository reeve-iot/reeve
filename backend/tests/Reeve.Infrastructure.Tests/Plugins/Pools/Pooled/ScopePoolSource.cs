using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;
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

    public DateTimeOffset? LostAt { get; set; }
}

internal abstract class ScopePoolSource : IAsyncDisposable
{
    public abstract ObservedTimeProvider Time { get; }

    public abstract PoolReplicaDirectory Directory { get; }

    public abstract DefaultPoolLaunch Launch { get; }

    public abstract Task StartAsync();

    public abstract Task<PoolConnection> PublishAsync(int launchNumber, Action<PoolSession> register);

    public abstract ValueTask DisposeAsync();
}

internal sealed class LaunchedScopePool(IPoolHostEndpoints[] endpoints) : ScopePoolSource
{
    private readonly SupervisorRig supervisor = new(ScopeRig.SessionHeartbeatSeconds, null, endpoints);

    public override ObservedTimeProvider Time => supervisor.Time;

    public override PoolReplicaDirectory Directory => supervisor.Replicas;

    public override DefaultPoolLaunch Launch => DefaultPoolLaunch.Child;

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
        Directory = new PoolReplicaDirectory(loggers.CreateLogger<PoolReplicaDirectory>(), Time);
        Sessions = new ExternalPoolSessions(
            new PoolSessionHost(Directory, endpoints, Time, loggers),
            Directory,
            metrics,
            lifetime,
            Time,
            loggers.CreateLogger<ExternalPoolSessions>(),
            Options.Create(new PluginPoolsOptions
            {
                HeartbeatSeconds = ScopeRig.SessionHeartbeatSeconds,
                Default = new DefaultPoolOptions { Launch = DefaultPoolLaunch.None },
            }));
    }

    public RecordingLoggerProvider Logs { get; } = new();

    public override ObservedTimeProvider Time { get; }

    public override PoolReplicaDirectory Directory { get; }

    public override DefaultPoolLaunch Launch => DefaultPoolLaunch.None;

    public ExternalPoolSessions Sessions { get; }

    public override Task StartAsync() => Sessions.StartAsync(CancellationToken.None);

    public override Task<PoolConnection> PublishAsync(int launchNumber, Action<PoolSession> register) =>
        ConnectAsync(PoolIds.Default, register);

    public async Task<PoolConnection> ConnectAsync(string poolId, Action<PoolSession> register)
    {
        var replicaId = PoolReplicaId.New();
        var process = new FakePoolProcess(new PoolLaunchRequest(poolId, replicaId, "Reeve.PluginHost.dll"), _ => { }, Environment.ProcessId);
        var accept = Sessions.AcceptAsync(poolId, null, Sessions.CloseStamp(poolId), new DuplexStream(process.FromPool, process.ToPool), CancellationToken.None, null);
        var pool = await Within(FakePool.ConnectAsync(process, replicaId.Value, poolId, register: register), $"pool '{poolId}' to receive the answer to its hello");
        if (!pool.Ack.Accepted)
        {
            throw new InvalidOperationException($"The sessions refused pool '{poolId}' with '{pool.Ack.Refusal}'; a pool that connects inside the grace of the previous one is refused, so the grace of the lost pool has to pass first.");
        }

        var replica = await Within(Directory.WaitForLocalAsync(poolId, CancellationToken.None), $"pool '{poolId}' to be published");
        var connection = new PoolConnection(poolId, process, pool, replica, accept);
        lock (gate)
        {
            connections.Add(connection);
        }

        return connection;
    }

    public async Task LoseAsync(PoolConnection connection)
    {
        connection.Process.ClosePoolSide();
        await Within(connection.Accept, $"the session of pool '{connection.PoolId}' to end and its replica to be unpublished");
        if (Directory.TryGetLocal(connection.PoolId) is not null)
        {
            throw new InvalidOperationException($"Pool '{connection.PoolId}' is still published after its session ended.");
        }

        connection.LostAt = Time.GetUtcNow();
    }

    public async Task PassGraceAsync(PoolConnection connection)
    {
        var lostAt = connection.LostAt
            ?? throw new InvalidOperationException($"Pool '{connection.PoolId}' was not lost; lose it before the grace passes.");
        var remaining = Sessions.Grace - (Time.GetUtcNow() - lostAt);
        await new ClockSteps(Step, EveryPublishedSessionAnswersAsync).PassAsync(Time, remaining);
        await Within(WhenCancelled(connection.Replica.Lost), $"pool '{connection.PoolId}' to be marked lost at the end of the grace");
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
            await connection.Pool.StopAsync();
            await connection.Process.DisposeAsync();
        }

        Sessions.Dispose();
        metrics.Dispose();
        loggers.Dispose();
    }

    private async Task EveryPublishedSessionAnswersAsync()
    {
        foreach (var replica in Directory.Published)
        {
            await Within(
                replica.Caller.CallAsync(
                    PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, default, CancellationToken.None),
                $"pool '{replica.PoolId}' to answer a call between two steps of the clock");
        }
    }

    private static Task WhenCancelled(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => cancelled.TrySetResult());
        return cancelled.Task;
    }

    private static async Task Within(Task task, string waitedFor)
    {
        try
        {
            await task.WaitAsync(HangGuard);
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"Waited {HangGuard.TotalSeconds:0} s for {waitedFor}.", timeout);
        }
    }

    private static async Task<T> Within<T>(Task<T> task, string waitedFor)
    {
        await Within((Task)task, waitedFor);
        return task.Result;
    }
}
