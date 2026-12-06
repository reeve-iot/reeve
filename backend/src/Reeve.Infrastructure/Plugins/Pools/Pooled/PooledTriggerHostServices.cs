using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledTriggerHostServices(Guid subjectId, ILogger logger) : IPluginHostServices
{
    public Guid SubjectId => subjectId;

    public IPluginAuditSink AuditSink => throw Unavailable(nameof(AuditSink));

    public IDeviceEventSink DeviceEvents => throw Unavailable(nameof(DeviceEvents));

    public IMemoryCache Cache => throw Unavailable(nameof(Cache));

    public ILogger Logger => logger;

    public IPluginIssueRegistry IssueRegistry => throw Unavailable(nameof(IssueRegistry));

    public IPluginDataProtector DataProtector => throw Unavailable(nameof(DataProtector));

    public string ReplicaId => "deny-all";

    public IReadOnlyCollection<string> GrantedPermissions => [];

    public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.NoTypes;

    public T? TryGet<T>()
        where T : class => null;

    private static InvalidOperationException Unavailable(string capability) => new(
        $"Capability '{capability}' is unavailable: a workflow trigger of a plugin type that runs in a pool has host services that hold a logger only.");
}
