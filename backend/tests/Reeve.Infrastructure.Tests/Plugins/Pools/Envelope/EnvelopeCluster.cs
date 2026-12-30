using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Metadata;
using Orleans.Providers;
using Orleans.Runtime;
using Orleans.Runtime.Hosting;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.PluginHost.Lifecycle;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class EnvelopeCluster : IAsyncDisposable
{
    public const string PoolId = "garage";

    private const string Cluster = "pool:garage";

    private IHost silo;
    private readonly int siloPort;
    private readonly Func<PoolLifecycle?, TimeProvider?, Task<(IHost Silo, PoolEnvelopeRuntime Runtime, ObserverHostCaller Host, HostReplicas Replicas)>> build;
    private readonly Func<IScopeHost, Task<IHost>> join;
    private readonly List<IHost> joined = [];
    private readonly List<IHost> clientHosts = [];
    private readonly GatewayConnections connections;
    private readonly int gatewayPort;

    private EnvelopeCluster(IHost silo, PoolHandlerRegistry handlers, PoolEnvelopeRuntime runtime, ObserverHostCaller host, HostReplicas replicas, int gatewayPort, RecordingGrainStorage storage, int siloPort, GatewayConnections connections, Func<PoolLifecycle?, TimeProvider?, Task<(IHost Silo, PoolEnvelopeRuntime Runtime, ObserverHostCaller Host, HostReplicas Replicas)>> build, Func<IScopeHost, Task<IHost>> join)
    {
        this.silo = silo;
        this.siloPort = siloPort;
        this.connections = connections;
        this.build = build;
        this.join = join;
        Storage = storage;
        Handlers = handlers;
        Runtime = runtime;
        Host = host;
        Replicas = replicas;
        this.gatewayPort = gatewayPort;
    }

    public PoolHandlerRegistry Handlers { get; }

    public RecordingGrainStorage Storage { get; }

    public PoolEnvelopeRuntime Runtime { get; private set; }

    public ObserverHostCaller Host { get; private set; }

    public HostReplicas Replicas { get; private set; }

    public IServiceProvider SiloServices => silo.Services;

    public static async Task<EnvelopeCluster> StartAsync(
        Action<PoolHandlerRegistry> registerInstance,
        Action<PoolHandlerRegistry> registerScope,
        TimeProvider? hostClock = null,
        PoolLifecycle? lifecycle = null,
        TimeProvider? runtimeClock = null,
        IScopeHost? scopes = null)
    {
        var (siloPort, gatewayPort) = FreePortPair();
        var handlers = new PoolHandlerRegistry();
        registerInstance(handlers);
        handlers.Seal();
        var scopeHandlers = new PoolHandlerRegistry();
        registerScope(scopeHandlers);
        scopeHandlers.Seal();
        var lifecycleHandlers = new PoolHandlerRegistry();
        lifecycleHandlers.Seal();
        var connections = new GatewayConnections();
        RecordingGrainStorage? storage = null;
        async Task<(IHost Silo, PoolEnvelopeRuntime Runtime, ObserverHostCaller Host, HostReplicas Replicas)> Build(PoolLifecycle? withLifecycle, TimeProvider? withClock, (int Silo, int Gateway) ports, IPEndPoint? primary, IScopeHost? withScopes)
        {
            ObserverHostCaller? host = null;
            HostReplicas? replicas = null;
            PoolEnvelopeRuntime? runtime = null;
            var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            builder.UseOrleans(orleans =>
            {
                orleans.UseLocalhostClustering(ports.Silo, ports.Gateway, primary, Cluster, Cluster);
                orleans.Configure<SiloMessagingOptions>(options => options.ClientDropTimeout = TimeSpan.FromSeconds(1));
                orleans.Configure<SiloConnectionOptions>(options => options.ConfigureGatewayInboundConnection(connections.Observe));
                orleans.Services.AddGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME, (services, _) =>
                    storage ??= new RecordingGrainStorage(services.GetRequiredService<IGrainStorageSerializer>(), services.GetRequiredService<IActivatorProvider>()));
                orleans.AddPoolEnvelope(services =>
                {
                    var homes = new BindingHomes();
                    replicas = new HostReplicas(new RegistryHostObservers(services.GetRequiredService<IGrainFactory>(), PoolId), homes, hostClock ?? TimeProvider.System, NullLogger.Instance);
                    host = new ObserverHostCaller(replicas, homes, hostClock ?? TimeProvider.System, "silo-test");
                    runtime = new PoolEnvelopeRuntime(handlers, scopeHandlers, lifecycleHandlers, homes, withClock ?? TimeProvider.System, NullLogger.Instance, withLifecycle ?? ScriptedLifecycle.Idle(), withScopes ?? InertScopeHost.Instance);
                    return runtime;
                });
            });
            var started = builder.Build();
            await started.StartAsync();
            _ = started.Services.GetRequiredService<PoolEnvelopeRuntime>();
            _ = started.Services.GetRequiredKeyedService<IGrainStorage>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME);
            return (started, runtime!, host!, replicas!);
        }

        var first = await Build(lifecycle, runtimeClock, (siloPort, gatewayPort), null, scopes);
        return new EnvelopeCluster(first.Silo, handlers, first.Runtime, first.Host, first.Replicas, gatewayPort, storage!, siloPort, connections, (withLifecycle, withClock) => Build(withLifecycle, withClock, (siloPort, gatewayPort), null, scopes), JoinAsync);

        async Task<IHost> JoinAsync(IScopeHost withScopes) =>
            (await Build(lifecycle, runtimeClock, FreePortPair(), new IPEndPoint(IPAddress.Loopback, siloPort), withScopes)).Silo;
    }

    public async Task JoinSiloAsync(IScopeHost scopes)
    {
        var second = await join(scopes);
        joined.Add(second);
        var address = second.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var manifests = silo.Services.GetRequiredService<IClusterManifestProvider>();
        if (manifests.Current.Silos.ContainsKey(address))
        {
            return;
        }

        await foreach (var manifest in manifests.Updates.WithCancellation(guard.Token))
        {
            if (manifest.Silos.ContainsKey(address))
            {
                return;
            }
        }
    }

    public async Task RestartSiloAsync(PoolLifecycle lifecycle, TimeProvider? runtimeClock = null)
    {
        await silo.StopAsync();
        silo.Dispose();
        var restarted = await build(lifecycle, runtimeClock);
        silo = restarted.Silo;
        Runtime = restarted.Runtime;
        Host = restarted.Host;
        Replicas = restarted.Replicas;
    }

    public async Task<IClusterClient> ClientAsync(TimeProvider? messagingClock = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        if (messagingClock is not null)
        {
            builder.Services.AddKeyedSingleton(TimeProviderNames.Messaging, messagingClock);
        }

        builder.UseOrleansClient(client =>
        {
            client.UseLocalhostClustering(gatewayPort, Cluster, Cluster);
            client.Configure<ClientMessagingOptions>(options => options.WaitForCancellationAcknowledgement = true);
        });
        var host = builder.Build();
        await host.StartAsync();
        clientHosts.Add(host);
        return host.Services.GetRequiredService<IClusterClient>();
    }

    public async Task KillClientAsync(IClusterClient client)
    {
        var host = clientHosts.Single(host => ReferenceEquals(host.Services.GetRequiredService<IClusterClient>(), client));
        clientHosts.Remove(host);
        var noticed = connections.NextClosed();
        using var noGrace = new CancellationTokenSource();
        await noGrace.CancelAsync();
        try
        {
            await host.StopAsync(noGrace.Token);
        }
        catch (OperationCanceledException)
        {
        }

        host.Dispose();
        await noticed;
    }

    public async Task StopClientAsync(IClusterClient client)
    {
        var host = clientHosts.Single(candidate => ReferenceEquals(candidate.Services.GetRequiredService<IClusterClient>(), client));
        clientHosts.Remove(host);
        var noticed = connections.NextClosed();
        await host.StopAsync();
        host.Dispose();
        await noticed;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in clientHosts)
        {
            await host.StopAsync();
            host.Dispose();
        }

        foreach (var host in joined)
        {
            await host.StopAsync();
            host.Dispose();
        }

        await silo.StopAsync();
        silo.Dispose();
    }

    public static IPoolClients ClientsOf(IClusterClient client)
    {
        var clients = Substitute.For<IPoolClients>();
        clients.For(PoolId).Returns(new PoolClientResult.Connected(client));
        return clients;
    }

    private static (int Silo, int Gateway) FreePortPair()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }
}

internal sealed class BackendReplica(IClusterClient client, string replicaId, PooledBindings bindings, PoolHostObserver observer)
{
    public IClusterClient Client { get; } = client;

    public string ReplicaId { get; } = replicaId;

    public PooledBindings Bindings { get; } = bindings;

    public PoolHostObserver Observer { get; } = observer;

    public GrainPoolCaller Caller(TimeProvider? clock = null) =>
        new(EnvelopeCluster.PoolId, EnvelopeCluster.ClientsOf(Client), Bindings, ReplicaId, clock ?? TimeProvider.System);

    public PooledBinding Bind(PooledBindingKind kind, string pluginTypeId, Guid subjectId)
    {
        var binding = new PooledBinding(kind, pluginTypeId, subjectId, Observer.ReplicaId, Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
        Bindings.Bind(binding);
        return binding;
    }
}
