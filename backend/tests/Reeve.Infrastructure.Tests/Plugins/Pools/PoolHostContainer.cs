using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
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
using Reeve.PluginHost.Protocol.Plugins;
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
    public const string ConnectingPoolId = "garage";

    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan RestartDelay = TimeSpan.FromMilliseconds(100);

    private readonly ServiceProvider provider;
    private readonly List<PoolLossRecovery> recoveries = [];
    private readonly List<ConnectedPoolProcess> externalProcesses = [];
    private readonly List<string> externalTokens = [];
    private readonly ConcurrentQueue<Exception> externalServeFaults = new();
    private LoopbackPoolGateway? externalGateway;
    private bool started;

    private PoolHostContainer(ServiceProvider provider, CapturingPoolLauncher launcher, RecordingLoggerProvider logs, PoolHostContainerOptions options, CapturedCreates creates)
    {
        Creates = creates;
        this.provider = provider;
        Launcher = launcher;
        Logs = logs;
        Options = options;
        PoolId = options.Transport == PoolTransport.WebSocket ? ConnectingPoolId : PoolIds.Default;
    }

    public string PoolId { get; }

    public ConnectedPoolProcess? ConnectedProcess { get; private set; }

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

    public IPoolReplicas Replicas => provider.GetRequiredService<IPoolReplicas>();

    public IPooledPluginTypes Types => provider.GetRequiredService<IPooledPluginTypes>();

    public TimeProvider Time => provider.GetRequiredService<TimeProvider>();

    public static PoolHostContainer Build(PoolHostContainerOptions options)
    {
        var websocket = options.Transport == PoolTransport.WebSocket;
        if (websocket && options.Clock is not null)
        {
            throw new InvalidOperationException("A container over the WebSocket runs the handshake, the heartbeat and the grace on the real clock; it takes no Clock.");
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
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new HostEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<IPoolProcessLauncher>();
        services.AddSingleton<IPoolProcessLauncher>(launcher);
        services.RemoveAll<IHostApplicationLifetime>();
        services.AddSingleton(options.Lifetime);
        if (options.Clock is { } clock)
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(clock);
        }

        services.Configure<PluginPoolsOptions>(pools =>
        {
            pools.Default.HostPath = Path.Combine(AppContext.BaseDirectory, DefaultPoolOptions.HostFileName);
            pools.Default.RestartDelay = RestartDelay;
            pools.Default.HeartbeatSeconds = options.HeartbeatSeconds;
            pools.EgressProxy = options.EgressProxy;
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

        if (websocket)
        {
            services.RemoveAll<IPoolAssignments>();
            services.AddSingleton<IPoolAssignments>(new ConnectingPoolAssignments());
        }

        var creates = new CapturedCreates();
        if (options.CaptureCreates || websocket)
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
        options.Replace?.Invoke(services);
        return new PoolHostContainer(services.BuildServiceProvider(), launcher, logs, options, creates);
    }

    public async Task StartAsync()
    {
        started = true;
        await Proxy.StartAsync(CancellationToken.None).WaitAsync(Guard);
        await Supervisor.StartAsync(CancellationToken.None).WaitAsync(Guard);
        if (Options.Transport == PoolTransport.WebSocket)
        {
            ConnectedProcess = await StartExternalPoolAsync(ConnectingPoolId);
            await ExternalReplicaAsync(ConnectingPoolId);
        }
    }

    public async Task<ConnectedPoolProcess> StartExternalPoolAsync(string poolId, string? filesBase = null)
    {
        if (externalGateway is null)
        {
            var sessions = provider.GetRequiredService<ExternalPoolSessions>();
            await sessions.StartAsync(CancellationToken.None);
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
        externalProcesses.Add(process);
        return process;
    }

    public IExternalPoolSessions ExternalSessions => provider.GetRequiredService<ExternalPoolSessions>();

    public bool HoldsNoExternalToken(string text) =>
        !externalTokens.Any(token => text.Contains(token, StringComparison.Ordinal));

    public Task<PoolReplica> ExternalReplicaAsync(string poolId) => PublishedReplicaAsync(poolId);

    public Task<PoolReplica> ReplicaAsync() => PublishedReplicaAsync(PoolId);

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
            publications ?? PoolDirectory, Bindings, manager, ExternalSessions, provider.GetRequiredService<ILogger<PoolLossRecovery>>());
        recoveries.Add(recovery);
        return recovery;
    }

    public IReadOnlyList<string> ErrorsOf<T>() =>
        Logs.Categorized
            .Where(entry => entry.Level >= LogLevel.Error && entry.Category == typeof(T).FullName)
            .Select(entry => entry.Message)
            .ToList();

    public async ValueTask DisposeAsync()
    {
        Exception? release = null;
        try
        {
            await ReleaseAsync();
        }
        catch (Exception exception)
        {
            release = exception;
        }

        var refusal = ChildServedRefusal();
        if (release is not null && refusal is not null)
        {
            throw new AggregateException(release, refusal);
        }

        if (release is not null)
        {
            ExceptionDispatchInfo.Capture(release).Throw();
        }

        if (refusal is not null)
        {
            throw refusal;
        }
    }

    private InvalidOperationException? ChildServedRefusal() =>
        Options.Transport == PoolTransport.WebSocket && Creates.TargetsCalledOn(PoolIds.Default).Where(target => target != ScopeTargets.Release).ToList() is { Count: > 0 } served
            ? new InvalidOperationException(
                $"The child pool '{PoolIds.Default}' served calls in a run over the WebSocket, where only pool '{ConnectingPoolId}' may serve plugin work: {string.Join(", ", served.Distinct())}.")
            : null;

    private async Task ReleaseAsync()
    {
        try
        {
            foreach (var recovery in recoveries)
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
                await sessions.AcceptAsync(poolId, closeStamp, stream, connection.Aborted);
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

    private sealed class ConnectingPoolAssignments : IPoolAssignments
    {
        public string PoolOf(string pluginTypeId) => ConnectingPoolId;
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
    public PoolTransport Transport { get; init; } = PoolTransport.Pipes;

    public IHostApplicationLifetime Lifetime { get; init; } = new TestHostApplicationLifetime();

    public TimeProvider? Clock { get; init; }

    public int HeartbeatSeconds { get; init; } = 5;

    public ClusterMutexOptions? MutexOptions { get; init; }

    public PoolEgressProxyOptions? EgressProxy { get; init; }

    public bool CaptureCreates { get; init; }

    public string? PluginsDirectory { get; init; }

    public Action<IServiceCollection>? Replace { get; init; }
}

internal sealed class ValidatesWithoutEgressProxySection : IValidateOptions<PluginPoolsOptions>
{
    private readonly PluginPoolsOptionsValidator validator = new();

    public ValidateOptionsResult Validate(string? name, PluginPoolsOptions options) =>
        validator.Validate(name, new PluginPoolsOptions
        {
            Default = options.Default,
            EgressProxy = options.EgressProxy is { Port: 0 } section
                ? new PoolEgressProxyOptions { ListenAddress = section.ListenAddress, Port = 1, AdvertisedHost = section.AdvertisedHost }
                : options.EgressProxy,
        });
}
