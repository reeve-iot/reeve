using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Storage;

namespace Reeve.PluginHost.Facade;

internal sealed partial class PoolFacades : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly IReadOnlySet<string> granted;
    private readonly Dictionary<Type, Registration> registrations = [];
    private readonly List<object> created = [];
    private readonly ILogger logger;
    private IReevePlugin? plugin;
    private readonly List<IAsyncDisposable> owned = [];
    private bool disposed;
    private bool published;

    public PoolFacades(CreateInstanceRequest request, HostCalls calls, TimeProvider timeProvider, ILogger logger, ILogger? pluginLogger = null)
    {
        RequireProxySettings(request);
        granted = request.Facades.ToHashSet(StringComparer.Ordinal);
        this.logger = logger;
        Add<IDeviceReadAccess>(HostFacades.DevicesRead, () => new PoolDeviceReadAccess(request.InstanceId, calls, TryGet<PoolStateFeeds>));
        Add<IDeviceControlAccess>(HostFacades.DevicesControl, () => new PoolDeviceControlAccess(request.InstanceId, calls));
        Add<IDeviceEventContribution>(HostFacades.DeviceEvents, () => new PoolDeviceEventContribution(request.InstanceId, calls));
        Add<ISceneControlAccess>(HostFacades.Scenes, () => new PoolSceneControlAccess(request.InstanceId, calls));
        Add<ISettingsStoreAccess>(HostFacades.Settings, () => new PoolSettingsStoreAccess(request.InstanceId, calls));
        Add<IOAuthClientTokenAccess>(HostFacades.OAuthTokens, () => new PoolOAuthClientTokenAccess(request.InstanceId, calls));
        Add<IPluginDistributedCache>(HostFacades.Cache, () => new PoolDistributedCache(request.InstanceId, calls));
        Add<IPushDeviceAccess>(HostFacades.PushDevices, () => new PoolPushDeviceAccess(request.InstanceId, calls));
        Add<IWorkloadCommandSender>(HostFacades.WorkloadCommands, () => new PoolWorkloadCommandSender(request.InstanceId, calls));
        Add<IWorkloadObservationView>(HostFacades.WorkloadObservation, () => new PoolWorkloadObservationView(request.InstanceId, calls));
        Add<IWorkloadEndpointResolver>(HostFacades.WorkloadEndpoints, () => new PoolWorkloadEndpointResolver(request.InstanceId, calls));
        Add<IPeerPluginInvoke>(HostFacades.Peers, () => new PoolPeerInvoke(request.InstanceId, calls));
        Add<IPluginConnectionOwnership>(HostFacades.ConnectionOwnership, () => new PoolConnectionOwnership(request.InstanceId, calls, timeProvider, logger, published));
        PoolEgressFacades.Register(this, request, calls, timeProvider, pluginLogger ?? logger);
        Add<IObjectStorageAccess>(HostFacades.Storage, () => new PoolObjectStorageAccess(new PoolObjectStorage(request.InstanceId, calls, timeProvider)));
        Add<PoolStateFeeds>(HostFacades.DevicesRead, () => new PoolStateFeeds(request.InstanceId, calls, pluginLogger ?? logger));
    }

    internal static void RequireProxySettings(CreateInstanceRequest request)
    {
        if (request.Egress is null && request.Facades.Contains(HostFacades.HttpEgress))
        {
            throw new InvalidOperationException("The backend granted http.egress without proxy settings.");
        }
    }

    public T? TryGet<T>()
        where T : class
    {
        object stub;
        IReevePlugin? attachTo = null;
        lock (gate)
        {
            if (!registrations.TryGetValue(typeof(T), out var registration) || !granted.Contains(registration.FacadeName))
            {
                return null;
            }

            if (registration.Stub is null)
            {
                if (disposed)
                {
                    return null;
                }

                registration.Stub = registration.Create();
                created.Add(registration.Stub);
                attachTo = plugin;
            }

            stub = registration.Stub;
        }

        if (attachTo is not null && stub is PoolConnectionOwnership ownership)
        {
            ownership.Attach(attachTo);
        }

        return (T)stub;
    }

    internal void MarkPublished()
    {
        PoolConnectionOwnership? ownership;
        lock (gate)
        {
            published = true;
            ownership = registrations.TryGetValue(typeof(IPluginConnectionOwnership), out var registration)
                ? registration.Stub as PoolConnectionOwnership
                : null;
        }

        ownership?.MarkReady();
    }

    internal void Attach(IReevePlugin created)
    {
        PoolConnectionOwnership? ownership;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            plugin = created;
            ownership = registrations.TryGetValue(typeof(IPluginConnectionOwnership), out var registration)
                ? registration.Stub as PoolConnectionOwnership
                : null;
        }

        ownership?.Attach(created);
    }

    internal T? TryGetCreated<T>()
        where T : class
    {
        lock (gate)
        {
            return registrations.TryGetValue(typeof(T), out var registration) ? registration.Stub as T : null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<object> stubs;
        List<IAsyncDisposable> pieces;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            plugin = null;
            stubs = created.ToList();
            pieces = owned.ToList();
        }

        stubs.Reverse();
        foreach (var stub in stubs)
        {
            try
            {
                switch (stub)
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception exception)
            {
                LogStubDisposeFailed(logger, exception, stub.GetType().Name);
            }
        }

        pieces.Reverse();
        foreach (var piece in pieces)
        {
            try
            {
                await piece.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogStubDisposeFailed(logger, exception, piece.GetType().Name);
            }
        }
    }

    internal void Own(IAsyncDisposable piece) => owned.Add(piece);

    internal void Add<T>(string facadeName, Func<T> stub)
        where T : class =>
        registrations.Add(typeof(T), new Registration(facadeName, stub));

    [LoggerMessage(Level = LogLevel.Error, Message = "The facade stub {StubType} failed to dispose.")]
    private static partial void LogStubDisposeFailed(ILogger logger, Exception exception, string stubType);

    private sealed class Registration(string facadeName, Func<object> create)
    {
        public string FacadeName { get; } = facadeName;

        public object? Stub { get; set; }

        public object Create() => create();
    }
}
