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

    private readonly IHost silo;
    private readonly List<IHost> clientHosts = [];
    private readonly int gatewayPort;

    private EnvelopeCluster(IHost silo, PoolHandlerRegistry handlers, PoolEnvelopeRuntime runtime, ObserverHostCaller host, int gatewayPort, RecordingGrainStorage storage)
    {
        this.silo = silo;
        Storage = storage;
        Handlers = handlers;
        Runtime = runtime;
        Host = host;
        this.gatewayPort = gatewayPort;
    }

    public PoolHandlerRegistry Handlers { get; }

    public RecordingGrainStorage Storage { get; }

    public PoolEnvelopeRuntime Runtime { get; }

    public ObserverHostCaller Host { get; }

    public IServiceProvider SiloServices => silo.Services;

    public static async Task<EnvelopeCluster> StartAsync(
        Action<PoolHandlerRegistry> registerInstance,
        Action<PoolHandlerRegistry> registerScope,
        TimeProvider? hostClock = null,
        PoolLifecycle? lifecycle = null,
        TimeProvider? runtimeClock = null)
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
        ObserverHostCaller? host = null;
        PoolEnvelopeRuntime? runtime = null;
        RecordingGrainStorage? storage = null;
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        builder.UseOrleans(orleans =>
        {
            orleans.UseLocalhostClustering(siloPort, gatewayPort, null, Cluster, Cluster);
            orleans.Services.AddGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME, (services, _) =>
                storage = new RecordingGrainStorage(services.GetRequiredService<IGrainStorageSerializer>(), services.GetRequiredService<IActivatorProvider>()));
            orleans.AddPoolEnvelope(services =>
            {
                var homes = new BindingHomes();
                host = new ObserverHostCaller(new RegistryHostObservers(services.GetRequiredService<IGrainFactory>(), PoolId), homes, hostClock ?? TimeProvider.System);
                runtime = new PoolEnvelopeRuntime(handlers, scopeHandlers, lifecycleHandlers, homes, runtimeClock ?? TimeProvider.System, NullLogger.Instance, lifecycle ?? ScriptedLifecycle.Idle());
                return runtime;
            });
        });
        var silo = builder.Build();
        await silo.StartAsync();
        _ = silo.Services.GetRequiredService<PoolEnvelopeRuntime>();
        _ = silo.Services.GetRequiredKeyedService<IGrainStorage>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME);
        return new EnvelopeCluster(silo, handlers, runtime!, host!, gatewayPort, storage!);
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

    public async ValueTask DisposeAsync()
    {
        foreach (var host in clientHosts)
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
        new(EnvelopeCluster.PoolId, EnvelopeCluster.ClientsOf(Client), Bindings, clock ?? TimeProvider.System);

    public PooledBinding Bind(PooledBindingKind kind, string pluginTypeId, Guid subjectId)
    {
        var binding = new PooledBinding(kind, pluginTypeId, subjectId, Observer.ReplicaId, Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
        Bindings.Bind(binding);
        return binding;
    }
}
