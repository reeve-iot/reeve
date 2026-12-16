using System.Text.Json;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolAssignmentForward(IPoolHostRule rule, Func<IPoolTypeForward> forward) : IPoolAssignmentForward
{
    public async Task<bool> ForwardAsync(
        Guid actorUserId, CapabilityCaller caller, string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        if (!rule.Holds(poolId))
        {
            return false;
        }

        try
        {
            var answer = await forward().ForwardAsync(
                new PoolTypeForwardDestination(poolId, pluginTypeId),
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
            throw PoolAssignCodes.Refusal(exception, pluginTypeId, poolId);
        }
        catch (Exception exception) when (exception is TimeoutException or JsonException)
        {
            throw PoolAssignmentRefusals.Unconfirmed(pluginTypeId, poolId);
        }
    }
}
