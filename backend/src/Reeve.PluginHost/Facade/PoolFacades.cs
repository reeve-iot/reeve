using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Cameras;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Storage;

namespace Reeve.PluginHost.Facade;

internal sealed partial class PoolFacades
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

    public PoolFacades(HostCallIdentity identity, ScopeGrant grant, HostCalls calls, TimeProvider timeProvider, ILogger logger, bool connectsFromOutside, ILogger? pluginLogger = null, IOutputPluginLocator? outputPlugins = null)
    {
        RequireProxySettings(grant);
        granted = grant.Facades.ToHashSet(StringComparer.Ordinal);
        this.logger = logger;
        Add<IDeviceReadAccess>(HostFacades.DevicesRead, () => new PoolDeviceReadAccess(identity, calls, TryGet<PoolStateFeeds>));
        Add<IDeviceControlAccess>(HostFacades.DevicesControl, () => new PoolDeviceControlAccess(identity.SubjectId, calls));
        Add<IDeviceEventContribution>(HostFacades.DeviceEvents, () => new PoolDeviceEventContribution(identity.SubjectId, calls));
        Add<ISceneControlAccess>(HostFacades.Scenes, () => new PoolSceneControlAccess(identity.SubjectId, calls));
        Add<ISettingsStoreAccess>(HostFacades.Settings, () => new PoolSettingsStoreAccess(identity.SubjectId, calls));
        Add<IOAuthClientTokenAccess>(HostFacades.OAuthTokens, () => new PoolOAuthClientTokenAccess(identity.SubjectId, calls));
        Add<IPluginDistributedCache>(HostFacades.Cache, () => new PoolDistributedCache(identity.SubjectId, calls));
        Add<IPushDeviceAccess>(HostFacades.PushDevices, () => new PoolPushDeviceAccess(identity.SubjectId, calls));
        Add<IWorkloadCommandSender>(HostFacades.WorkloadCommands, () => new PoolWorkloadCommandSender(identity.SubjectId, calls));
        Add<IWorkloadObservationView>(HostFacades.WorkloadObservation, () => new PoolWorkloadObservationView(identity.SubjectId, calls));
        Add<IWorkloadEndpointResolver>(HostFacades.WorkloadEndpoints, () => new PoolWorkloadEndpointResolver(identity.SubjectId, calls));
        Add<IPeerPluginInvoke>(HostFacades.Peers, () => new PoolPeerInvoke(identity.SubjectId, calls));
        Add<IPluginConnectionOwnership>(HostFacades.ConnectionOwnership, () => new PoolConnectionOwnership(identity.SubjectId, calls, timeProvider, logger, published));
        if (outputPlugins is not null)
        {
            AddUngranted(outputPlugins);
        }

        PoolEgressFacades.Register(this, identity, grant, calls, timeProvider, pluginLogger ?? logger, connectsFromOutside: connectsFromOutside);
        Add<IObjectStorageAccess>(HostFacades.Storage, () => new PoolObjectStorageAccess(new PoolObjectStorage(identity.SubjectId, calls, timeProvider)));
        if (identity.ForInstance)
        {
            Add<PoolStateFeeds>(HostFacades.DevicesRead, () => new PoolStateFeeds(identity.SubjectId, calls, pluginLogger ?? logger));
            CameraSessions = new PoolCameraSessions(identity.SubjectId, calls, pluginLogger ?? logger);
        }
    }

    internal static void RequireProxySettings(ScopeGrant grant)
    {
        if (grant.Egress is null && grant.Facades.Contains(HostFacades.HttpEgress))
        {
            throw new InvalidOperationException("The backend granted http.egress without proxy settings.");
        }
    }

    internal PoolCameraSessions? CameraSessions { get; }

    public T? TryGet<T>()
        where T : class
    {
        object stub;
        IReevePlugin? attachTo = null;
        lock (gate)
        {
            if (!registrations.TryGetValue(typeof(T), out var registration) || (registration.FacadeName is not null && !granted.Contains(registration.FacadeName)))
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

    public async ValueTask DisposeAsync(TeardownClock clock)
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
            clock.Enter($"the facade {stub.GetType().Name}");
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

        if (CameraSessions is { } cameras)
        {
            await cameras.DisposeAsync(clock).ConfigureAwait(false);
        }

        pieces.Reverse();
        foreach (var piece in pieces)
        {
            clock.Enter($"the facade {piece.GetType().Name}");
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

    private void AddUngranted<T>(T instance)
        where T : class =>
        registrations.Add(typeof(T), new Registration(null, () => instance));

    private sealed class Registration(string? facadeName, Func<object> create)
    {
        public string? FacadeName { get; } = facadeName;

        public object? Stub { get; set; }

        public object Create() => create();
    }
}
