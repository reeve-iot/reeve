using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class SupervisorRig : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ILoggerFactory loggerFactory;
    private readonly List<FakePool> pools = [];

    public SupervisorRig(Action<DefaultPoolOptions>? configure = null, params IPoolHostEndpoints[] endpoints)
        : this(DefaultPoolLaunch.Child, configure, endpoints)
    {
    }

    public SupervisorRig(int heartbeatSeconds, Action<DefaultPoolOptions>? configure = null, params IPoolHostEndpoints[] endpoints)
        : this(DefaultPoolLaunch.Child, configure, endpoints, heartbeatSeconds)
    {
    }

    public SupervisorRig(DefaultPoolLaunch launch, Action<DefaultPoolOptions>? configure = null, params IPoolHostEndpoints[] endpoints)
        : this(launch, configure, endpoints, PoolLiveness.DefaultHeartbeatSeconds)
    {
    }

    private SupervisorRig(DefaultPoolLaunch launch, Action<DefaultPoolOptions>? configure, IPoolHostEndpoints[] endpoints, int heartbeatSeconds)
    {
        var poolOptions = new DefaultPoolOptions { Launch = launch, HostPath = "Reeve.PluginHost.dll" };
        configure?.Invoke(poolOptions);
        var options = Options.Create(new PluginPoolsOptions { Default = poolOptions, HeartbeatSeconds = heartbeatSeconds });
        loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Replicas = new PoolReplicaDirectory(loggerFactory.CreateLogger<PoolReplicaDirectory>(), TimeProvider.System);
        Metrics = new PoolMetrics();
        Supervisor = new DefaultPoolSupervisor(
            Launcher,
            options,
            new PoolLaunches(options),
            Time,
            loggerFactory,
            Lifetime,
            Replicas,
            new PoolSessionHost(Replicas, endpoints, Time, loggerFactory),
            Metrics);
    }

    public TestHostApplicationLifetime Lifetime { get; } = new();

    public ObservedTimeProvider Time { get; } = new();

    public FakePoolLauncher Launcher { get; } = new();

    public RecordingLoggerProvider Logs { get; } = new();

    public PoolReplicaDirectory Replicas { get; }

    public PoolMetrics Metrics { get; }

    public DefaultPoolSupervisor Supervisor { get; }

    public Task StartAsync() => Supervisor.StartAsync(CancellationToken.None);

    public Task StopAsync() => Supervisor.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

    public async Task AdvanceShutdownTimersUntilKilledAsync(FakePoolProcess process)
    {
        var shutdown = new DefaultPoolOptions().ShutdownTimeout;
        await Time.WaitForTimerAsync(shutdown).WaitAsync(HangGuard);
        var started = Time.GetUtcNow();
        while (!process.Killed.IsCompleted)
        {
            var seen = Time.CreatedCount(shutdown);
            Time.Advance(shutdown);
            await Task.WhenAny(process.Killed, Time.WaitForTimerAsync(shutdown, seen + 1)).WaitAsync(HangGuard);
        }

        (Time.GetUtcNow() - started).Should().Be(shutdown * 2, "the kill follows the request deadline and then the exit window");
    }

    public async Task<(FakePoolProcess Process, FakePool Pool, PoolReplica Replica)> PublishAsync(int launchNumber, Action<PoolSession>? register = null)
    {
        var process = await Launcher.LaunchNumberAsync(launchNumber).WaitAsync(HangGuard);
        var pool = await ConnectAsync(process, register: register);
        var replica = await Replicas.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        return (process, pool, replica);
    }

    public async Task<FakePool> ConnectAsync(FakePoolProcess process, Guid? replicaId = null, string poolId = PoolIds.Default, bool answersShutdown = true, Action? onShutdown = null, Action<PoolSession>? register = null)
    {
        var pool = await FakePool.ConnectAsync(process, replicaId, poolId, answersShutdown, onShutdown, register);
        pools.Add(pool);
        return pool;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pool in pools)
        {
            pool.AnswerShutdown();
        }

        await Supervisor.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        foreach (var pool in pools)
        {
            await pool.StopAsync();
        }

        Supervisor.Dispose();
        Metrics.Dispose();
        loggerFactory.Dispose();
    }
}
