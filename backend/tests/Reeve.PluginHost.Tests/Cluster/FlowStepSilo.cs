using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Hosting;
using Orleans.Providers;
using Orleans.Runtime;
using Orleans.Runtime.Hosting;
using Orleans.Runtime.Placement;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class FlowStepSilo : IAsyncDisposable
{
    public const string ClusterId = "pool:flow-steps";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly IHost host;

    private readonly List<IHost> clients = [];
    private bool stopped;

    private FlowStepSilo(PoolRig rig, BindingHomes homes, IHost host, int gatewayPort)
    {
        Rig = rig;
        Homes = homes;
        this.host = host;
        GatewayPort = gatewayPort;
    }

    public int GatewayPort { get; }

    public PoolRig Rig { get; }

    public BindingHomes Homes { get; }

    public IGrainFactory Grains => host.Services.GetRequiredService<IGrainFactory>();

    public SiloAddress Address => host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    public static async Task<(FlowStepSilo Scope, FlowStepSilo Instance)> StartPairAsync(
        Action<PoolRig, BindingHomes>? beforeInstanceRigStarts = null,
        IPoolObservations? observations = null,
        Action<PoolRig, BindingHomes>? beforeScopeRigStarts = null,
        SharedGrainStorage? storage = null,
        bool unboundedStop = false,
        Func<string, IGrainFactory, BindingHomes, IPoolCaller>? hostCallers = null,
        TimeProvider? instanceSiloClock = null,
        Func<Task>? beforeInstanceSiloLeavesActive = null)
    {
        var ports = FreePorts(4);
        var shared = observations ?? new ScriptedObservations();
        var scopeCalls = new DeferredInstanceCalls();
        var instanceCalls = new DeferredInstanceCalls();
        var scope = await StartAsync(ports[0], ports[1], null, scopeCalls, beforeScopeRigStarts, shared, storage, hostCallers: hostCallers is null ? null : (grains, homes) => hostCallers(InstanceMoveSilos.Target, grains, homes));
        var instance = await StartAsync(ports[2], ports[3], new IPEndPoint(IPAddress.Loopback, ports[0]), instanceCalls, beforeInstanceRigStarts, shared, storage, unboundedStop, hostCallers is null ? null : (grains, homes) => hostCallers(InstanceMoveSilos.Source, grains, homes), instanceSiloClock, beforeInstanceSiloLeavesActive);
        await scope.WaitUntilSeesAsync(instance.Address);
        await instance.WaitUntilSeesAsync(scope.Address);
        scopeCalls.Use(new PlacedInstanceCalls(new GrainInstanceCalls(scope.Grains, TimeProvider.System), instance.Address));
        instanceCalls.Use(new PlacedInstanceCalls(new GrainInstanceCalls(instance.Grains, TimeProvider.System), scope.Address));
        return (scope, instance);
    }

    public async Task WaitUntilSeesAsync(SiloAddress peer)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        var membership = host.Services.GetRequiredService<IClusterMembershipService>();
        await UntilAsync(membership.CurrentSnapshot, membership.MembershipUpdates, snapshot => snapshot.Members.TryGetValue(peer, out var member) && member.Status == SiloStatus.Active, guard.Token);
        var manifests = host.Services.GetRequiredService<IClusterManifestProvider>();
        await UntilAsync(manifests.Current, manifests.Updates, manifest => manifest.Silos.ContainsKey(peer), guard.Token);
    }

    public async Task StopGracefullyAsync()
    {
        stopped = true;
        await host.StopAsync();
    }

    public async Task StopWithinAsync(TimeSpan budget)
    {
        stopped = true;
        using var bound = new CancellationTokenSource(budget);
        try
        {
            await host.StopAsync(bound.Token);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
        }
    }

    public async Task<SiloStatus> WhenNoLongerActiveAsync(SiloAddress peer)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        var membership = host.Services.GetRequiredService<IClusterMembershipService>();
        var status = SiloStatus.Active;
        await UntilAsync(
            membership.CurrentSnapshot,
            membership.MembershipUpdates,
            snapshot =>
            {
                status = snapshot.Members.TryGetValue(peer, out var member) ? member.Status : SiloStatus.None;
                return status != SiloStatus.Active;
            },
            guard.Token);
        return status;
    }

    public async Task KillAsync()
    {
        stopped = true;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            await host.StopAsync(cancelled.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<IClusterClient> ClientAsync()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        builder.UseOrleansClient(client => client.UseLocalhostClustering(GatewayPort, ClusterId, ClusterId));
        var clientHost = builder.Build();
        await clientHost.StartAsync();
        clients.Add(clientHost);
        return clientHost.Services.GetRequiredService<IClusterClient>();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var clientHost in clients)
        {
            await clientHost.StopAsync();
            clientHost.Dispose();
        }

        if (!stopped)
        {
            await host.StopAsync();
        }

        host.Dispose();
        await Rig.DisposeAsync();
    }

    private static async Task<FlowStepSilo> StartAsync(int siloPort, int gatewayPort, IPEndPoint? primary, DeferredInstanceCalls? calls, Action<PoolRig, BindingHomes>? beforeRigStarts = null, IPoolObservations? observations = null, SharedGrainStorage? storage = null, bool unboundedStop = false, Func<IGrainFactory, BindingHomes, IPoolCaller>? hostCallers = null, TimeProvider? clock = null, Func<Task>? beforeLeavingActive = null)
    {
        var homes = new BindingHomes();
        var rig = await PoolRig.StartAsync(beforeStart: started => beforeRigStarts?.Invoke(started, homes), instanceCalls: calls, homes: homes, observations: observations);
        var instances = new PoolHandlerRegistry();
        var lifecycle = new PoolHandlerRegistry();
        PoolHandlerComposition.RegisterInstanceSide(new RoutedHandlers(instances, lifecycle, EnvelopeTargets.InstanceLifecycle), rig.Host, PoolEndpointSets.All);
        instances.Seal();
        var scopes = new PoolHandlerRegistry();
        scopes.Seal();
        lifecycle.Seal();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        if (unboundedStop)
        {
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);
        }

        if (clock is not null)
        {
            builder.Services.AddSingleton(clock);
        }

        if (beforeLeavingActive is not null)
        {
            builder.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(new HeldActiveStop(beforeLeavingActive));
        }

        builder.UseOrleans(orleans =>
        {
            orleans.UseLocalhostClustering(siloPort, gatewayPort, primary, ClusterId, ClusterId);
            if (storage is null)
            {
                orleans.AddMemoryGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME);
            }
            else
            {
                orleans.Services.AddGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME, (services, _) => storage.Bind(services));
            }

            orleans.AddPoolEnvelope(services => new PoolEnvelopeRuntime(
                instances,
                scopes,
                lifecycle,
                homes,
                TimeProvider.System,
                NullLogger.Instance,
                new PoolLifecycle(new PoolInstanceRuntime(rig.Host), new HostInstanceSpecs(hostCallers?.Invoke(services.GetRequiredService<IGrainFactory>(), homes) ?? rig.Caller, homes), "build-1"),
                rig.Types));
        });
        var started = builder.Build();
        await started.StartAsync();
        _ = started.Services.GetRequiredService<PoolEnvelopeRuntime>();
        return new FlowStepSilo(rig, homes, started, gatewayPort);
    }

    private static async Task UntilAsync<T>(T current, IAsyncEnumerable<T> updates, Func<T, bool> seen, CancellationToken cancellationToken)
    {
        if (seen(current))
        {
            return;
        }

        await foreach (var update in updates.WithCancellation(cancellationToken))
        {
            if (seen(update))
            {
                return;
            }
        }
    }

    private static int[] FreePorts(int count)
    {
        var listeners = Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (var listener in listeners)
            {
                listener.Start();
            }

            return listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }
    }
}

internal sealed class HeldActiveStop(Func<Task> released) : ILifecycleParticipant<ISiloLifecycle>
{
    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(HeldActiveStop), ServiceLifecycleStage.Active, _ => Task.CompletedTask, cancellationToken => released().WaitAsync(cancellationToken));
}

internal sealed class DeferredInstanceCalls : IInstanceCalls
{
    private IInstanceCalls? target;

    public void Use(IInstanceCalls calls) => target = calls;

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string callTarget,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken) =>
        (target ?? throw new InvalidOperationException("The silo has not been wired to its peer yet."))
            .CallAsync(instanceId, callTarget, request, requestInfo, responseInfo, deadline, cancellationToken);
}

internal sealed class PlacedInstanceCalls(IInstanceCalls inner, SiloAddress silo) : IInstanceCalls
{
    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, silo);
        try
        {
            return await inner.CallAsync(instanceId, target, request, requestInfo, responseInfo, deadline, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }
}
