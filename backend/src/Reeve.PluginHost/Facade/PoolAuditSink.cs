using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolAuditSink(Guid instanceId, HostCalls calls) : IPluginAuditSink
{
    public Task WriteAsync(
        string action,
        string entityType,
        Guid? entityId = null,
        Guid? actorUserId = null,
        object? metadata = null,
        CancellationToken cancellationToken = default) =>
        calls.OrderedAsync(
            BaselineTargets.Audit,
            () => new AuditRequest(instanceId, action, entityType, entityId, actorUserId, PluginValues.ToOptionalElement(metadata)),
            PoolPluginJson.Default.AuditRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
}
