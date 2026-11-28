using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginHostServices : IPluginHostServices, IAsyncDisposable
{
    private readonly IReadOnlyDictionary<Type, object> bag;
    private readonly IReadOnlyCollection<object> ownedResources;

    public PluginHostServices(
        IPluginAuditSink auditSink,
        IDeviceEventSink deviceEvents,
        IMemoryCache cache,
        ILogger logger,
        IPluginIssueRegistry issueRegistry,
        IPluginDataProtector dataProtector,
        string replicaId,
        IReadOnlyCollection<string> grantedPermissions,
        PluginDeviceTypeScope grantedDeviceTypes,
        IReadOnlyDictionary<Type, object> bag,
        IReadOnlyCollection<object> ownedResources)
    {
        AuditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
        DeviceEvents = deviceEvents ?? throw new ArgumentNullException(nameof(deviceEvents));
        Cache = cache ?? throw new ArgumentNullException(nameof(cache));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        IssueRegistry = issueRegistry ?? throw new ArgumentNullException(nameof(issueRegistry));
        DataProtector = dataProtector ?? throw new ArgumentNullException(nameof(dataProtector));
        ReplicaId = replicaId ?? throw new ArgumentNullException(nameof(replicaId));
        GrantedPermissions = grantedPermissions?.ToArray() ?? Array.Empty<string>();
        GrantedDeviceTypes = grantedDeviceTypes ?? PluginDeviceTypeScope.AllTypes;
        this.bag = bag ?? throw new ArgumentNullException(nameof(bag));
        this.ownedResources = ownedResources ?? throw new ArgumentNullException(nameof(ownedResources));
    }

    public IPluginAuditSink AuditSink { get; }
    public IDeviceEventSink DeviceEvents { get; }
    public IMemoryCache Cache { get; }
    public ILogger Logger { get; }
    public IPluginIssueRegistry IssueRegistry { get; }
    public IPluginDataProtector DataProtector { get; }
    public string ReplicaId { get; }
    public IReadOnlyCollection<string> GrantedPermissions { get; }
    public PluginDeviceTypeScope GrantedDeviceTypes { get; }

    internal PluginGrantSnapshot? GrantSnapshot { get; init; }

    public T? TryGet<T>() where T : class => bag.TryGetValue(typeof(T), out var v) ? (T)v : null;

    public async ValueTask DisposeAsync()
    {
        var values = ownedResources.Distinct(ReferenceEqualityComparer.Instance).ToArray();
        var leakedSubscriptions = values.OfType<PluginScopedDeviceStateFeed>().Sum(value => value.PendingSubscriptions)
            + values.OfType<PluginScopedTypedDeviceStateFeed>().Sum(value => value.PendingSubscriptions);
        var leakedConnections = values.OfType<ScopedMqttEgress>().Sum(value => value.PendingConnections);
        if (leakedSubscriptions > 0 || leakedConnections > 0)
            Logger.LogWarning("Plugin host services released with {Subscriptions} feed subscriptions and {Connections} MQTT connections still owned; host is releasing them.", leakedSubscriptions, leakedConnections);
        foreach (var value in values)
        {
            try
            {
                if (value is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (value is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Failed to release a plugin-owned host resource."); }
        }
    }
}
