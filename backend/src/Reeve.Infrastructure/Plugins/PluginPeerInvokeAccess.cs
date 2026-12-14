using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginPeerInvokeAccess(
    Guid pluginInstanceId,
    string callerPluginTypeId,
    IPluginInstanceManager pluginInstanceManager,
    IPluginAuditSink auditSink) : IPeerPluginInvoke
{
    public IReadOnlyCollection<PeerPluginRef> GetPeers() =>
        pluginInstanceManager.GetPeerCallableInstances()
            .Where(p => p.InstanceId != pluginInstanceId)
            .Select(p => new PeerPluginRef(p.InstanceId, p.PluginTypeId))
            .ToArray();

    public async Task<string> InvokeAsync(string pluginTypeId, string payload, Guid? instanceId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        ArgumentNullException.ThrowIfNull(payload);

        var candidates = pluginInstanceManager.GetPeerCallableInstances()
            .Where(p => p.InstanceId != pluginInstanceId)
            .Where(p => string.Equals(p.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (instanceId is { } id)
            candidates = candidates.Where(p => p.InstanceId == id).ToList();

        if (candidates.Count == 0)
        {
            await AuditAsync(pluginTypeId, instanceId, "unavailable").ConfigureAwait(false);
            throw new PeerPluginNotAvailableException(
                pluginTypeId,
                instanceId is { } i ? $"Instance '{i}' is not a running peer-callable instance of this type." : null);
        }

        if (candidates.Count > 1)
        {
            await AuditAsync(pluginTypeId, instanceId, "ambiguous").ConfigureAwait(false);
            throw new PeerPluginAmbiguousException(pluginTypeId, candidates.Count);
        }

        var target = candidates[0];

        if (PeerCallDepth.Current >= PeerCallDepth.Max)
        {
            await AuditAsync(pluginTypeId, target.InstanceId, "depth-exceeded").ConfigureAwait(false);
            throw new PeerInvokeException($"Peer call depth limit ({PeerCallDepth.Max}) exceeded.");
        }

        var caller = new PeerCallContext(callerPluginTypeId, pluginInstanceId);

        using var depth = PeerCallDepth.Enter(PeerCallDepth.Current + 1);
        try
        {
            return await target.Handler.HandlePeerCallAsync(caller, payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await AuditAsync(pluginTypeId, target.InstanceId, "cancelled").ConfigureAwait(false);
            throw;
        }
        catch (PeerInvokeException)
        {
            await AuditAsync(pluginTypeId, target.InstanceId, "failed").ConfigureAwait(false);
            throw;
        }
        catch (PooledPluginCallException exception) when (PoolForwardCodes.RanNothing(exception.Code))
        {
            await AuditAsync(pluginTypeId, target.InstanceId, "unavailable").ConfigureAwait(false);
            throw new PeerPluginNotAvailableException(pluginTypeId, PoolCallLimits.CutMessage(exception.Message));
        }
        catch (Exception)
        {
            await AuditAsync(pluginTypeId, target.InstanceId, "failed").ConfigureAwait(false);
            throw new PeerInvokeException($"Peer '{pluginTypeId}' failed to handle the call.");
        }
    }

    private Task AuditAsync(string targetPluginTypeId, Guid? targetInstanceId, string outcome) =>
        auditSink.WriteAsync(
            action: "peer-invoke",
            entityType: "plugin",
            entityId: targetInstanceId,
            metadata: new { targetPluginTypeId, outcome },
            cancellationToken: CancellationToken.None);
}
