using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolAuditSink(Guid instanceId, IPoolCaller host) : IPluginAuditSink
{
    public async Task WriteAsync(
        string action,
        string entityType,
        Guid? entityId = null,
        Guid? actorUserId = null,
        object? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var request = new AuditRequest(instanceId, action, entityType, entityId, actorUserId, PluginValues.ToOptionalElement(metadata));
        await host.CallAsync(
            HostTargets.Audit,
            request,
            PoolPluginJson.Default.AuditRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolHostServices.OptionsFor(instanceId),
            cancellationToken).ConfigureAwait(false);
    }
}
