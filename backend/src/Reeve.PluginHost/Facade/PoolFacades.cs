using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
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
    private bool disposed;

    public PoolFacades(CreateInstanceRequest request, HostCalls calls, TimeProvider timeProvider, ILogger logger, ILogger? instanceLogger = null)
    {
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
        Add<IObjectStorageAccess>(HostFacades.Storage, () => new PoolObjectStorageAccess(new PoolObjectStorage(request.InstanceId, calls, timeProvider)));
        Add<PoolStateFeeds>(HostFacades.DevicesRead, () => new PoolStateFeeds(request.InstanceId, calls, instanceLogger ?? logger));
    }

    public T? TryGet<T>()
        where T : class
    {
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
            }

            return (T)registration.Stub;
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<object> stubs;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            stubs = created.ToList();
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
    }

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
