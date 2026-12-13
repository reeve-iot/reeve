using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.Tests.Shared;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public enum PoolTransport
{
    Pipes,
    WebSocket,
}

internal sealed class PoolHostContainer : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan RestartDelay = TimeSpan.FromMilliseconds(100);

    private const int PipesHeartbeatSeconds = 5;
    private const int WebSocketHeartbeatSeconds = 8;
    private const int ClockHeartbeatSeconds = 30;

    private readonly ServiceProvider provider;
    private readonly List<PoolLossRecovery> recoveries = [];
    private readonly List<PoolPublishRecovery> publishRecoveries = [];
    private readonly Lock processesGate = new();
    private readonly List<ConnectedPoolProcess> externalProcesses = [];
    private readonly List<string> externalTokens = [];
    private readonly ConcurrentQueue<Exception> externalServeFaults = new();
    private readonly GraceClock? graceClock;
    private readonly SessionEnds sessionEnds;
    private readonly int heartbeatSeconds;
    private LoopbackPoolGateway? externalGateway;
    private readonly Dictionary<string, Loss> losses = [];
    private bool started;

    private PoolHostContainer(
        ServiceProvider provider, CapturingPoolLauncher launcher, RecordingLoggerProvider logs, PoolHostContainerOptions options, CapturedCreates creates,
        GraceClock? graceClock, SessionEnds sessionEnds, int heartbeatSeconds)
    {
        this.graceClock = graceClock;
        this.sessionEnds = sessionEnds;
        this.heartbeatSeconds = heartbeatSeconds;
        Creates = creates;
        this.provider = provider;
        Launcher = launcher;
        Logs = logs;
        Options = options;
    }

    public ConnectedPoolProcess? ConnectedProcess { get; private set; }

    public IReadOnlyList<ConnectedPoolProcess> ConnectedProcesses
    {
        get
        {
            lock (processesGate)
            {
                return [.. externalProcesses];
            }
        }
    }

    public CapturedCreates Creates { get; }

    public CapturingPoolLauncher Launcher { get; }

    public RecordingLoggerProvider Logs { get; }

    public PoolHostContainerOptions Options { get; }

    public IServiceProvider Services => provider;

    public PoolReplicaDirectory PoolDirectory => provider.GetRequiredService<PoolReplicaDirectory>();

    public DefaultPoolSupervisor Supervisor => provider.GetRequiredService<DefaultPoolSupervisor>();

    public PooledBindings Bindings => provider.GetRequiredService<PooledBindings>();

    public PooledHandles Handles => provider.GetRequiredService<PooledHandles>();

    public PooledLeases Leases => provider.GetRequiredService<PooledLeases>();

    public PoolEgressGrants Grants => provider.GetRequiredService<PoolEgressGrants>();

    public PoolEgressProxy Proxy => provider.GetRequiredService<PoolEgressProxy>();

    public PoolEgressAccess Egress => provider.GetRequiredService<PoolEgressAccess>();

    public PoolCalls Calls => provider.GetRequiredService<PoolCalls>();

    public IClusterSlots Slots => provider.GetRequiredService<IClusterSlots>();

    public IPoolReplicas Replicas => provider.GetRequiredService<IPoolReplicas>();

    public IPoolHostRule HostRule => provider.GetRequiredService<IPoolHostRule>();

    public IPoolHostRefusals HostRefusals => provider.GetRequiredService<IPoolHostRefusals>();

    public IPooledPluginTypes Types => provider.GetRequiredService<IPooledPluginTypes>();

    public TimeProvider Time => provider.GetRequiredService<TimeProvider>();

    public static PoolHostContainer Build(PoolHostContainerOptions options)
    {
        var websocket = options.Transport == PoolTransport.WebSocket;
        var heartbeat = HeartbeatOf(options, websocket);
        GraceClock? graceClock = null;
        var clock = options.Clock;
        if (websocket && clock is null)
        {
            graceClock = new GraceClock(new PluginPoolsOptions { HeartbeatSeconds = heartbeat }.SessionGrace(), strict: true);
            clock = graceClock;
        }

        if (websocket && options.EgressProxy is null)
        {
            options = options with { EgressProxy = new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "127.0.0.1" } };
        }

        var logs = new RecordingLoggerProvider();
        var launcher = new CapturingPoolLauncher();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
            ["Coordination:Clustered"] = options.Clustered ? "true" : "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new HostEnvironment());
        services.AddPermissivePluginGenerationGuard(FixedPoolAssignments.FixtureTypeIds);
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<IPoolProcessLauncher>();
        services.AddSingleton<IPoolProcessLauncher>(launcher);
        services.RemoveAll<IHostApplicationLifetime>();
        services.AddSingleton(options.Lifetime);
        services.RemoveAll<IClusterSlots>();
        services.AddSingleton(options.Slots ?? new FakeSlots(clock ?? TimeProvider.System));
        var sessionEnds = new SessionEnds();
        services.AddSingleton<IPoolHostEndpoints>(sessionEnds);
        if (clock is not null)
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(clock);
        }

        services.Configure<PluginPoolsOptions>(pools =>
        {
            pools.Default.HostPath = Path.Combine(AppContext.BaseDirectory, DefaultPoolOptions.HostFileName);
            pools.Default.RestartDelay = RestartDelay;
            pools.HeartbeatSeconds = heartbeat;
            pools.EgressProxy = options.EgressProxy;
            if (websocket)
            {
                pools.Default.Launch = DefaultPoolLaunch.None;
            }
        });
        if (options.EgressProxy is not null)
        {
            services.RemoveAll<IValidateOptions<PluginPoolsOptions>>();
            services.AddSingleton<IValidateOptions<PluginPoolsOptions>, ValidatesWithoutEgressProxySection>();
        }

        if (options.MutexOptions is { } mutex)
        {
            services.RemoveAll<IOptions<ClusterMutexOptions>>();
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(mutex));
        }

        var creates = new CapturedCreates();
        if (options.CaptureCreates)
        {
            services.RemoveAll<IPoolReplicas>();
            services.AddSingleton<IPoolReplicas>(provider =>
            {
                creates.Replicas = provider.GetRequiredService<PoolReplicaDirectory>();
                return creates;
            });
        }

        services.RemoveAll<PluginRegistry>();
        services.AddSingleton(new PluginRegistry(
            new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])));
        if (options.PluginsDirectory is { } pluginsDirectory)
            services.Configure<PluginsOptions>(plugins => plugins.PluginsDirectory = pluginsDirectory);
        if (options.HostTable is { } hostTable)
        {
            services.RemoveAll<Reeve.Application.ReplicaStatus.IPoolHostTable>();
            services.AddSingleton(hostTable);
        }

        options.Replace?.Invoke(services);
        return new PoolHostContainer(services.BuildServiceProvider(), launcher, logs, options, creates, graceClock, sessionEnds, heartbeat);
    }

    public async Task StartAsync()
    {
        started = true;
        await Proxy.StartAsync(CancellationToken.None).WaitAsync(Guard);
        if (!Options.HostStartsServices)
        {
            await Supervisor.StartAsync(CancellationToken.None).WaitAsync(Guard);
        }

        if (Options.Transport == PoolTransport.WebSocket)
        {
            ConnectedProcess = await StartExternalPoolAsync(PoolIds.Default);
            await ExternalReplicaAsync(PoolIds.Default);
        }
    }

    public async Task<ConnectedPoolProcess> StartExternalPoolAsync(string poolId, string? filesBase = null)
    {
        if (externalGateway is null)
        {
            var sessions = provider.GetRequiredService<ExternalPoolSessions>();
            if (!Options.HostStartsServices)
            {
                await sessions.StartAsync(CancellationToken.None);
            }

            externalGateway = await LoopbackPoolGateway.StartServingAsync(connection => ServeExternalAsync(sessions, connection));
        }

        var token = PoolTokens.Generate().Raw;
        externalTokens.Add(token);
        var variables = new Dictionary<string, string>
        {
            [ConnectedPoolProcess.PoolIdVariable] = poolId,
            [ConnectedPoolProcess.UrlVariable] = externalGateway.Address.ToString(),
            [ConnectedPoolProcess.TokenVariable] = token,
        };
        if (filesBase is not null)
        {
            variables[ConnectedPoolProcess.FilesDirectoryVariable] = filesBase;
        }

        var process = ConnectedPoolProcess.Start(variables);
        lock (processesGate)
        {
            externalProcesses.Add(process);
        }

        return process;
    }

    public IExternalPoolSessions ExternalSessions => provider.GetRequiredService<ExternalPoolSessions>();

    public bool HoldsNoExternalToken(string text) =>
        !externalTokens.Any(token => text.Contains(token, StringComparison.Ordinal));

    public Task<PoolReplica> ExternalReplicaAsync(string poolId) => PublishedReplicaAsync(poolId);

    public Task<PoolReplica> ReplicaAsync() => PublishedReplicaAsync(PoolIds.Default);

    private async Task<PoolReplica> PublishedReplicaAsync(string poolId)
    {
        try
        {
            return await PoolDirectory.WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(Guard);
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"{timeout.Message}{Environment.NewLine}{EvidenceOrItsFailure(poolId)}", timeout);
        }
    }

    private string EvidenceOrItsFailure(string poolId)
    {
        try
        {
            return EvidenceOfWait(poolId);
        }
        catch (Exception failure)
        {
            return $"The evidence of the wait could not be collected ({failure.GetType().Name}).";
        }
    }

    private string EvidenceOfWait(string poolId)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"No replica of pool '{poolId}' was published within {Guard.TotalSeconds:0} s.");
        for (var index = 0; index < externalProcesses.Count; index++)
        {
            text.AppendLine($"External pool process #{index + 1}: {externalProcesses[index].ExitState}.");
            text.AppendLine($"Its error output: {Printable(externalProcesses[index].ErrorText)}");
        }

        text.AppendLine("Backend log lines:");
        foreach (var entry in Logs.Categorized)
        {
            text.AppendLine($"  {entry.Level} {entry.Category}: {Printable(entry.Message)}");
        }

        return text.ToString();
    }

    private string Printable(string text) =>
        HoldsNoExternalToken(text) ? text : "[withheld: the text holds a token]";

    public PoolLossRecovery NewLossRecovery(IPluginInstanceManager manager, IPoolPublications? publications = null)
    {
        var recovery = new PoolLossRecovery(
            publications ?? PoolDirectory, Bindings, manager, ExternalSessions, NSubstitute.Substitute.For<IPoolLossOutage>(), provider.GetRequiredService<ILogger<PoolLossRecovery>>());
        recoveries.Add(recovery);
        return recovery;
    }

    public async Task StartPublishRecoveryAsync(PluginInstanceManager manager, PluginRuntimeRecords records)
    {
        records.MarkBootFinished();
        var recovery = new PoolPublishRecovery(
            PoolDirectory, manager, provider.GetRequiredService<IPoolAssignments>(), new SafeModeState(false, null), records,
            provider.GetRequiredService<PoolLaunches>(), provider.GetRequiredService<ILogger<PoolPublishRecovery>>());
        publishRecoveries.Add(recovery);
        await recovery.StartAsync(CancellationToken.None).WaitAsync(Guard);
    }

    public IReadOnlyList<string> ErrorsOf<T>() =>
        Logs.Categorized
            .Where(entry => entry.Level >= LogLevel.Error && entry.Category == typeof(T).FullName)
            .Select(entry => entry.Message)
            .ToList();

    public async ValueTask DisposeAsync() => await ReleaseAsync();

    public async Task LosePoolAsync()
    {
        graceClock?.ThrowIfFaulted();
        if (losses.ContainsKey(PoolIds.Default))
        {
            throw new InvalidOperationException("The pool of this container was lost and has not returned; call PoolReturnsAsync before losing it again.");
        }

        var replica = PoolDirectory.TryGetLocal(PoolIds.Default)
            ?? throw new InvalidOperationException("The default pool of this container is not connected; there is nothing to lose.");
        var observed = AdvanceableClock();
        var launches = Launcher.Launched.Count;
        var restartTimers = observed?.CreatedCount(RestartDelay) ?? 0;
        var graceTimers = observed?.CreatedCount(ExternalSessions.Grace) ?? 0;
        var graceTimer = graceClock?.ExpectGraceTimer();
        var lostAt = Options.Clock?.GetUtcNow();
        if (Options.Transport == PoolTransport.WebSocket)
        {
            await ConnectedProcess!.DisposeAsync().AsTask().WaitAsync(Guard);
        }
        else
        {
            using var child = Process.GetProcessById(replica.ProcessId);
            child.Kill();
        }

        await Within(sessionEnds.EndedAsync(replica), "the session of the lost pool to end");
        if (Options.Transport == PoolTransport.WebSocket)
        {
            await Within(
                graceTimer ?? observed!.WaitForTimerAsync(ExternalSessions.Grace, graceTimers + 1),
                "the backend to start the grace of the lost pool");
            graceClock?.ThrowIfFaulted();
        }

        losses[PoolIds.Default] = new Loss(replica, launches, restartTimers, lostAt);
    }

    public async Task AbandonPoolAsync()
    {
        graceClock?.ThrowIfFaulted();
        if (Options.Transport != PoolTransport.WebSocket)
        {
            throw new InvalidOperationException("Only a pool that connects stays unlaunched after it is abandoned; a pipes container kills it and relaunches it.");
        }

        if (losses.ContainsKey(PoolIds.Default))
        {
            throw new InvalidOperationException("The pool of this container was lost and has not returned; call PoolReturnsAsync before abandoning it.");
        }

        var replica = PoolDirectory.TryGetLocal(PoolIds.Default)
            ?? throw new InvalidOperationException("The default pool of this container is not connected; there is nothing to abandon.");
        var observed = AdvanceableClock();
        var graceTimers = observed?.CreatedCount(ExternalSessions.Grace) ?? 0;
        var graceTimer = graceClock?.ExpectGraceTimer();
        var lostAt = Options.Clock?.GetUtcNow();
        Replicas.Abandon(replica.ReplicaId, "the test abandons the pool");
        await Within(sessionEnds.EndedAsync(replica), "the session of the abandoned pool to end");
        await Within(
            graceTimer ?? observed!.WaitForTimerAsync(ExternalSessions.Grace, graceTimers + 1),
            "the backend to start the grace of the abandoned pool");
        graceClock?.ThrowIfFaulted();
        losses[PoolIds.Default] = new Loss(replica, Launcher.Launched.Count, 0, lostAt);
    }

    public Task LoseExternalPoolAsync(string poolId, ConnectedPoolProcess process) =>
        EndExternalSessionAsync(poolId, () => process.DisposeAsync().AsTask());

    public async Task EndExternalSessionAsync(string poolId, Func<Task> ends)
    {
        graceClock?.ThrowIfFaulted();
        if (losses.ContainsKey(poolId))
        {
            throw new InvalidOperationException($"The pool '{poolId}' of this container was lost and has not returned; call ExternalPoolReturnsAsync before ending its session again.");
        }

        var replica = PoolDirectory.TryGetLocal(poolId)
            ?? throw new InvalidOperationException($"The pool '{poolId}' of this container is not connected; there is nothing to lose.");
        var observed = AdvanceableClock();
        if (observed is null && graceClock is null)
        {
            throw new InvalidOperationException("A container without a controlled clock cannot pass the grace of a lost pool; give it a Clock or run it over the WebSocket without one.");
        }

        var graceTimers = observed?.CreatedCount(ExternalSessions.Grace) ?? 0;
        var graceTimer = graceClock?.ExpectGraceTimer();
        var lostAt = Options.Clock?.GetUtcNow();
        await ends();
        await Within(sessionEnds.EndedAsync(replica), $"the session of the pool '{poolId}' to end");
        await Within(
            graceTimer ?? observed!.WaitForTimerAsync(ExternalSessions.Grace, graceTimers + 1),
            $"the backend to start the grace of the pool '{poolId}'");
        graceClock?.ThrowIfFaulted();
        losses[poolId] = new Loss(replica, 0, 0, lostAt);
    }

    public async Task PassGraceOfLostPoolAsync(string poolId = PoolIds.Default)
    {
        graceClock?.ThrowIfFaulted();
        var lost = losses.GetValueOrDefault(poolId)
            ?? throw new InvalidOperationException($"The pool '{poolId}' of this container was not lost; call LosePoolAsync or LoseExternalPoolAsync first.");
        await PassGraceAsync(lost);
        losses.Remove(poolId);
    }

    public async Task<ConnectedPoolProcess> ExternalPoolReturnsAsync(string poolId, string? filesBase = null)
    {
        graceClock?.ThrowIfFaulted();
        var lost = losses.GetValueOrDefault(poolId)
            ?? throw new InvalidOperationException($"The pool '{poolId}' of this container was not lost; call LoseExternalPoolAsync first.");
        await PassGraceAsync(lost);
        losses.Remove(poolId);
        return await StartExternalPoolAsync(poolId, filesBase);
    }

    public async Task<PoolReplica> PoolReturnsAsync(Func<Task>? whileAbsent = null)
    {
        graceClock?.ThrowIfFaulted();
        var lost = losses.GetValueOrDefault(PoolIds.Default) ?? throw new InvalidOperationException("The pool of this container was not lost; call LosePoolAsync first.");
        if (whileAbsent is not null && Options.Transport == PoolTransport.Pipes && Options.Clock is null)
        {
            throw new InvalidOperationException("A pipes container without a Clock relaunches its pool after a real delay; there is no window in which the pool is absent and the test can act.");
        }

        if (Options.Transport == PoolTransport.WebSocket)
        {
            await PassGraceAsync(lost);
            if (whileAbsent is not null)
            {
                await whileAbsent();
            }

            ConnectedProcess = await StartExternalPoolAsync(PoolIds.Default);
        }
        else
        {
            await Within(WhenCancelled(lost.Replica.Lost), "the lost pool to be marked lost");
            if (AdvanceableClock() is { } observed)
            {
                await Within(observed.WaitForTimerAsync(RestartDelay, lost.RestartTimers + 1), "the supervisor to wait out its restart delay");
                if (whileAbsent is not null)
                {
                    await whileAbsent();
                }

                await AdvanceAsync(observed, RestartDelay);
            }

            await Launcher.WaitForLaunchesAsync(lost.Launches + 1).WaitAsync(Guard);
        }

        losses.Remove(PoolIds.Default);
        return await ReplicaAsync();
    }

    private ObservedTimeProvider? AdvanceableClock() =>
        Options.Clock switch
        {
            null => null,
            ObservedTimeProvider observed => observed,
            _ => throw new InvalidOperationException($"The clock of this container ({Options.Clock.GetType().Name}) cannot be advanced and observed; losing and recovering the pool needs an ObservedTimeProvider."),
        };

    private async Task PassGraceAsync(Loss lost)
    {
        if (AdvanceableClock() is { } observed)
        {
            var steps = Options.Steps ?? new ClockSteps(TimeSpan.FromSeconds(heartbeatSeconds), EveryPublishedSessionAnswersAsync);
            var remaining = ExternalSessions.Grace - (observed.GetUtcNow() - lost.At!.Value);
            await GracePass.PassAsync(PoolDirectory, observed, steps, remaining, lost.Replica);
            return;
        }
        else if (graceClock is not null)
        {
            graceClock.PassGrace();
        }
        else
        {
            throw new InvalidOperationException("A container without a controlled clock cannot pass the grace of a lost pool.");
        }

        await Within(WhenCancelled(lost.Replica.Lost), "the lost pool to be marked lost at the end of the grace");
    }

    private async Task AdvanceAsync(ObservedTimeProvider clock, TimeSpan by) =>
        await Within(Task.Run(() => clock.Advance(by)), $"the clock to advance by {by}");

    public Task EveryPublishedSessionAnswersAsync() => GracePass.EveryPublishedSessionAnswersAsync(PoolDirectory);

    private static Task WhenCancelled(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => cancelled.TrySetResult());
        return cancelled.Task;
    }

    private async Task Within(Task task, string waitedFor)
    {
        try
        {
            await task.WaitAsync(Guard);
        }
        catch (TimeoutException timeout)
        {
            graceClock?.ThrowIfFaulted();
            throw new TimeoutException($"Waited {Guard.TotalSeconds:0} s for {waitedFor}.", timeout);
        }
    }

    private static int HeartbeatOf(PoolHostContainerOptions options, bool websocket)
    {
        if (!websocket)
        {
            return options.HeartbeatSeconds ?? PipesHeartbeatSeconds;
        }

        if (options.Clock is null)
        {
            return options.HeartbeatSeconds ?? WebSocketHeartbeatSeconds;
        }

        if (options.HeartbeatSeconds is { } chosen && chosen != ClockHeartbeatSeconds)
        {
            throw new InvalidOperationException($"A container over the WebSocket with a Clock requires heartbeat {ClockHeartbeatSeconds}, not {chosen}: the real pool process ends a quiet session after 3 x heartbeat of real time, and the clock advances faster.");
        }

        return ClockHeartbeatSeconds;
    }

    private sealed record Loss(PoolReplica Replica, int Launches, int RestartTimers, DateTimeOffset? At);

    private sealed class SessionEnds : IPoolHostEndpoints
    {
        private readonly ConcurrentDictionary<Guid, CancellationToken> ended = new();

        public void Register(Reeve.PluginHost.Protocol.Session.PoolSession session, PoolReplicaId replicaId) => ended[replicaId.Value] = session.Ended;

        public Task EndedAsync(PoolReplica replica) => ended.TryGetValue(replica.ReplicaId.Value, out var token)
            ? WhenCancelled(token)
            : throw new InvalidOperationException($"The session of replica {replica.ReplicaId.Value} was not registered with the container.");
    }

    private async Task ReleaseAsync()
    {
        graceClock?.StopChecking();
        try
        {
            foreach (var recovery in recoveries)
            {
                await recovery.StopAsync(CancellationToken.None).WaitAsync(Guard);
            }

            foreach (var recovery in publishRecoveries)
            {
                await recovery.StopAsync(CancellationToken.None).WaitAsync(Guard);
            }

            if (started)
            {
                await StopSupervisorAsync();
            }
        }
        finally
        {
            try
            {
                await Launcher.KillAllAndWaitAsync();
            }
            finally
            {
                try
                {
                    await StopExternalAsync();
                }
                finally
                {
                    foreach (var recovery in recoveries)
                    {
                        recovery.Dispose();
                    }

                    foreach (var recovery in publishRecoveries)
                    {
                        recovery.Dispose();
                    }

                    await provider.DisposeAsync();
                }
            }
        }
    }

    private async Task ServeExternalAsync(ExternalPoolSessions sessions, LoopbackPoolConnection connection)
    {
        var poolId = connection.Path[PoolGatewayRoute.Prefix.Length..];
        var closeStamp = sessions.CloseStamp(poolId);
        var stream = await connection.AcceptAsync();
        await using (stream)
        {
            try
            {
                await sessions.AcceptAsync(poolId, TestPoolTokenHashes.Hash, closeStamp, stream, connection.Aborted, TestPoolTokenHashes.Current);
            }
            catch (OperationCanceledException) when (connection.Aborted.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                externalServeFaults.Enqueue(exception);
            }
        }
    }

    private async Task StopExternalAsync()
    {
        var failures = new List<Exception>();
        foreach (var process in externalProcesses)
        {
            await Attempt(() => process.DisposeAsync().AsTask(), failures);
        }

        if (externalGateway is not null)
        {
            await Attempt(() => provider.GetRequiredService<ExternalPoolSessions>().StopAsync(CancellationToken.None).WaitAsync(Guard), failures);
            await Attempt(() => externalGateway.DisposeAsync().AsTask(), failures);
        }

        failures.AddRange(externalServeFaults);
        if (failures.Count > 0)
        {
            throw new AggregateException("The external pool rig failed.", failures);
        }
    }

    private static async Task Attempt(Func<Task> step, List<Exception> failures)
    {
        try
        {
            await step();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    private async Task StopSupervisorAsync()
    {
        var stopping = Supervisor.StopAsync(CancellationToken.None);
        if (await Task.WhenAny(stopping, Task.Delay(Guard)) != stopping)
        {
            Launcher.KillAll();
        }

        await stopping.WaitAsync(Guard);
    }

    private sealed class HostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();

        public string EnvironmentName { get; set; } = Environments.Development;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}

internal sealed record PoolHostContainerOptions
{
    public PoolTransport Transport { get; init; } = PoolTransport.WebSocket;

    public IHostApplicationLifetime Lifetime { get; init; } = new TestHostApplicationLifetime();

    public TimeProvider? Clock { get; init; }

    public int? HeartbeatSeconds { get; init; }

    public ClusterMutexOptions? MutexOptions { get; init; }

    public IClusterSlots? Slots { get; init; }

    public ClockSteps? Steps { get; init; }

    public PoolEgressProxyOptions? EgressProxy { get; init; }

    public bool CaptureCreates { get; init; }

    public bool Clustered { get; init; }

    public Reeve.Application.ReplicaStatus.IPoolHostTable? HostTable { get; init; }

    public bool HostStartsServices { get; init; }

    public string? PluginsDirectory { get; init; }

    public Action<IServiceCollection>? Replace { get; init; }
}

internal sealed record ClockSteps(TimeSpan Step, Func<Task> AfterEachStep)
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public async Task PassAsync(ObservedTimeProvider clock, TimeSpan by)
    {
        for (var remaining = by; remaining > TimeSpan.Zero; remaining -= Step)
        {
            var slice = remaining < Step ? remaining : Step;
            await Waited(Task.Run(() => clock.Advance(slice)), $"the clock to advance by {slice}");
            await Waited(AfterEachStep(), $"every session to answer and every held mutex to renew after the clock advanced by {slice}");
        }
    }

    private static async Task Waited(Task task, string waitedFor)
    {
        try
        {
            await task.WaitAsync(Guard);
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"Waited {Guard.TotalSeconds:0} s for {waitedFor}.", timeout);
        }
    }
}

internal sealed class ValidatesWithoutEgressProxySection : IValidateOptions<PluginPoolsOptions>
{
    private readonly PluginPoolsOptionsValidator validator = new(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

    public ValidateOptionsResult Validate(string? name, PluginPoolsOptions options) =>
        validator.Validate(name, new PluginPoolsOptions
        {
            Default = options.Default,
            EgressProxy = options.EgressProxy is { Port: 0 } section
                ? new PoolEgressProxyOptions { ListenAddress = section.ListenAddress, Port = 1, AdvertisedHost = section.AdvertisedHost }
                : options.EgressProxy,
        });
}
