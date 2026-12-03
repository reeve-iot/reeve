using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolHostServices : IPluginHostServices, IAsyncDisposable
{
    public static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan TimedCallMargin = TimeSpan.FromSeconds(10);

    private readonly PoolMemoryCache cache = new();
    private readonly HostCalls calls;
    private readonly PoolLogForwarder logForwarder;

    public PoolHostServices(CreateInstanceRequest request, IPoolCaller host, TimeProvider timeProvider, ILoggerFactory loggerFactory)
    {
        PoolFacades.RequireProxySettings(request);
        calls = new HostCalls(request.InstanceId, request.BindingId, host);
        logForwarder = new PoolLogForwarder(request.InstanceId, calls, timeProvider);
        Logger = new PoolLogger(logForwarder, (LogLevel)request.MinimumLogLevel);
        Facades = new PoolFacades(request, calls, timeProvider, loggerFactory.CreateLogger<PoolFacades>(), Logger);
        AuditSink = new PoolAuditSink(request.InstanceId, calls);
        DeviceEvents = new PoolDeviceEventSink(request.InstanceId, calls);
        IssueRegistry = new PoolIssueRegistry(request.InstanceId, calls);
        DataProtector = new PoolDataProtector(request.InstanceId, calls);
        RefreshContexts = new PoolOAuthRefreshContexts(request.InstanceId, calls);
        ReplicaId = request.ReplicaId;
        GrantedPermissions = request.GrantedPermissions.ToArray();
        GrantedDeviceTypes = ScopeOf(request);
    }

    public IPluginAuditSink AuditSink { get; }

    public IDeviceEventSink DeviceEvents { get; }

    public IMemoryCache Cache => cache;

    public ILogger Logger { get; }

    public IPluginIssueRegistry IssueRegistry { get; }

    public IPluginDataProtector DataProtector { get; }

    public string ReplicaId { get; }

    internal PoolFacades Facades { get; }

    internal PoolOAuthRefreshContexts RefreshContexts { get; }

    public IReadOnlyCollection<string> GrantedPermissions { get; }

    public PluginDeviceTypeScope GrantedDeviceTypes { get; }

    public T? TryGet<T>()
        where T : class => Facades.TryGet<T>();

    public async ValueTask DisposeAsync()
    {
        await Facades.DisposeAsync().ConfigureAwait(false);
        await logForwarder.DisposeAsync().ConfigureAwait(false);
        cache.Dispose();
        calls.Close();
    }

    private static PluginDeviceTypeScope ScopeOf(CreateInstanceRequest request)
    {
        if (request.AllDeviceTypesGranted)
        {
            return PluginDeviceTypeScope.AllTypes;
        }

        var scope = PluginDeviceTypeScope.FromNames(request.GrantedDeviceTypes);
        return scope.IsAllTypes ? PluginDeviceTypeScope.NoTypes : scope;
    }
}
