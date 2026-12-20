using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class TriggerHostEndpoints(HostEndpoints endpoints, PooledTriggerArms arms) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId) =>
        endpoints.Handle(
            handlers,
            replicaId,
            TriggerHostTargets.Fire,
            PoolPluginJson.Default.TriggerFireRequest,
            PoolProtocolJson.Default.PoolEmpty,
            request => request.SubjectId,
            FireAsync,
            BindingKinds.Type);

    private async Task<PoolEmpty> FireAsync(PooledBinding binding, TriggerFireRequest request, CancellationToken cancellationToken)
    {
        if (request.FireKey is { Length: > PoolCallLimits.MaxErrorMessageLength })
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The fire key is longer than {PoolCallLimits.MaxErrorMessageLength} characters.");
        }

        var arm = arms.Find(binding)
            ?? throw new PoolCallException(HostFaultCodes.FacadeNotGranted, "The binding is not an armed trigger.");
        if (arm.Stopped)
        {
            return new PoolEmpty();
        }

        await arm.Context.FireAsync(request.FireKey, PoolJsonValues.ToClr(request.Payload), cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }
}
