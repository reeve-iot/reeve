using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolHostServices : IPluginHostServices, IAsyncDisposable
{
    public static readonly TimeSpan TimedCallMargin = TimeSpan.FromSeconds(10);

    private readonly PoolMemoryCache cache;
    private readonly HostCalls calls;
    private readonly PoolLogForwarder logForwarder;
    private readonly TimeProvider timeProvider;

    public PoolHostServices(HostCallIdentity identity, ScopeGrant grant, IPoolCaller host, TimeProvider timeProvider, ILoggerFactory loggerFactory, IOutputPluginLocator? outputPlugins = null)
    {
        if (grant.CacheMaxEntries < 1)
        {
            throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "The grant allows no cache entries.");
        }

        PoolFacades.RequireProxySettings(grant);
        this.timeProvider = timeProvider;
        cache = new PoolMemoryCache(grant.CacheMaxEntries);
        calls = new HostCalls(identity, host);
        logForwarder = new PoolLogForwarder(identity.SubjectId, calls);
        Logger = new PoolLogger(logForwarder, (LogLevel)grant.MinimumLogLevel);
        Facades = new PoolFacades(identity, grant, calls, timeProvider, loggerFactory.CreateLogger<PoolFacades>(), pluginLogger: Logger, outputPlugins: outputPlugins);
        AuditSink = new PoolAuditSink(identity.SubjectId, calls);
        DeviceEvents = new PoolDeviceEventSink(identity.SubjectId, calls);
        IssueRegistry = new PoolIssueRegistry(identity.SubjectId, calls);
        DataProtector = new PoolDataProtector(identity.SubjectId, calls);
        RefreshContexts = new PoolOAuthRefreshContexts(identity.SubjectId, calls);
        ReplicaId = grant.ReplicaId;
        GrantedPermissions = grant.GrantedPermissions.ToArray();
        GrantedDeviceTypes = ScopeOf(grant);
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

    internal TimeProvider TimeProvider => timeProvider;

    internal Task<TResponse> CallHostAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken) =>
        calls.CallAsync(target, request, requestInfo, responseInfo, cancellationToken);

    internal Task<TResponse> OrderedHostAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken) =>
        calls.OrderedAsync(target, request, requestInfo, responseInfo, cancellationToken);

    internal Task<TResponse> UnboundedHostAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        string work,
        CancellationToken cancellationToken) =>
        calls.UnboundedAsync(target, request, requestInfo, responseInfo, work, cancellationToken);

    public ValueTask DisposeAsync() => DisposeAsync(new TeardownClock(PoolDeadlines.Teardown, timeProvider));

    public async ValueTask DisposeAsync(TeardownClock clock)
    {
        await Facades.DisposeAsync(clock).ConfigureAwait(false);
        await logForwarder.DisposeAsync(clock).ConfigureAwait(false);
        cache.Dispose();
        calls.Close();
    }

    private static PluginDeviceTypeScope ScopeOf(ScopeGrant grant)
    {
        if (grant.AllDeviceTypesGranted)
        {
            return PluginDeviceTypeScope.AllTypes;
        }

        var scope = PluginDeviceTypeScope.FromNames(grant.GrantedDeviceTypes);
        return scope.IsAllTypes ? PluginDeviceTypeScope.NoTypes : scope;
    }
}
