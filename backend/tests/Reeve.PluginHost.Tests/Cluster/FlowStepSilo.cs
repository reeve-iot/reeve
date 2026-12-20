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
using Orleans.Runtime.Placement;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class FlowStepSilo : IAsyncDisposable
{
    private const string ClusterId = "pool:flow-steps";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly IHost host;

    private FlowStepSilo(PoolRig rig, BindingHomes homes, IHost host)
    {
        Rig = rig;
        Homes = homes;
        this.host = host;
    }

    public PoolRig Rig { get; }

    public BindingHomes Homes { get; }

    public IGrainFactory Grains => host.Services.GetRequiredService<IGrainFactory>();

    public SiloAddress Address => host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    public static async Task<(FlowStepSilo Scope, FlowStepSilo Instance)> StartPairAsync(Action<PoolRig, BindingHomes>? beforeInstanceRigStarts = null, IPoolObservations? observations = null)
    {
        var ports = FreePorts(4);
        var shared = observations ?? new ScriptedObservations();
        var scopeCalls = new DeferredInstanceCalls();
        var instanceCalls = new DeferredInstanceCalls();
        var scope = await StartAsync(ports[0], ports[1], null, scopeCalls, observations: shared);
        var instance = await StartAsync(ports[2], ports[3], new IPEndPoint(IPAddress.Loopback, ports[0]), instanceCalls, beforeInstanceRigStarts, shared);
        await scope.WaitUntilSeesAsync(instance.Address);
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

    public async ValueTask DisposeAsync()
    {
        await host.StopAsync();
        host.Dispose();
        await Rig.DisposeAsync();
    }

    private static async Task<FlowStepSilo> StartAsync(int siloPort, int gatewayPort, IPEndPoint? primary, DeferredInstanceCalls? calls, Action<PoolRig, BindingHomes>? beforeRigStarts = null, IPoolObservations? observations = null)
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
        builder.UseOrleans(orleans =>
        {
            orleans.UseLocalhostClustering(siloPort, gatewayPort, primary, ClusterId, ClusterId);
            orleans.AddMemoryGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME);
            orleans.AddPoolEnvelope(_ => new PoolEnvelopeRuntime(
                instances,
                scopes,
                lifecycle,
                homes,
                TimeProvider.System,
                NullLogger.Instance,
                new PoolLifecycle(new PoolInstanceRuntime(rig.Host), new HostInstanceSpecs(rig.Caller, homes), "build-1"),
                rig.Types));
        });
        var started = builder.Build();
        await started.StartAsync();
        _ = started.Services.GetRequiredService<PoolEnvelopeRuntime>();
        return new FlowStepSilo(rig, homes, started);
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
