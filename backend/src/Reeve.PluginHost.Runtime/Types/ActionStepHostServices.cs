using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Facade;

namespace Reeve.PluginHost.Types;

internal sealed class ActionStepHostServices(PoolHostServices step, PoolHostServices instance) : IPluginHostServices
{
    public IPluginAuditSink AuditSink => instance.AuditSink;

    public IDeviceEventSink DeviceEvents => instance.DeviceEvents;

    public IMemoryCache Cache => step.Cache;

    public ILogger Logger => instance.Logger;

    public IPluginIssueRegistry IssueRegistry => instance.IssueRegistry;

    public IPluginDataProtector DataProtector => instance.DataProtector;

    public string ReplicaId => step.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => step.GrantedPermissions;

    public PluginDeviceTypeScope GrantedDeviceTypes => step.GrantedDeviceTypes;

    public T? TryGet<T>()
        where T : class => step.TryGet<T>();
}
