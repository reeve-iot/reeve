using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolAssignmentForward(
    IPoolHostRule rule,
    Func<IPoolHostTable> table,
    ReplicaProcessIdentity process,
    Func<IPoolTypeForward> forward) : IPoolAssignmentForward
{
    public async Task<bool> ForwardAsync(
        Guid actorUserId, CapabilityCaller caller, string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        if (!rule.Holds(poolId))
        {
            return false;
        }

        var hosts = await table().ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!hosts.Known || hosts.HostOf(poolId) is not { HostProcessId: { } processId } host || processId == process.Local.ProcessId)
        {
            throw PoolAssignmentRefusals.NotPoolHost(PoolHostRefusals.AssignmentRefusal(pluginTypeId, poolId, hosts));
        }

        var destination = new PoolTypeForwardDestination(new ReplicaProcess(host.HostReplicaId, processId), poolId, host.PoolReplicaId, pluginTypeId);
        try
        {
            var answer = await forward().ForwardAsync(
                destination,
                PoolTypeForwardOperations.PoolAssign,
                PoolTypeForwardWire.WriteAssignRequest(new PoolTypeAssignRequest(actorUserId, caller)),
                PoolForwardBudget.Assign,
                callId: null,
                run: null,
                cancellationToken).ConfigureAwait(false);
            PoolTypeForwardWire.ReadAssignAnswer(answer);
            return true;
        }
        catch (PooledPluginCallException exception)
        {
            throw PoolAssignCodes.Refusal(exception, pluginTypeId, poolId, host.HostReplicaId);
        }
        catch (Exception exception) when (exception is TimeoutException or JsonException)
        {
            throw PoolAssignmentRefusals.Unconfirmed(pluginTypeId, poolId, host.HostReplicaId);
        }
    }
}
