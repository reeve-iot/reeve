using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class HostEndpoints(PooledInstances instances)
{
    public void Handle<TRequest, TResponse>(
        PoolSession session,
        PoolReplicaId replicaId,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<TRequest, Guid> instanceOf,
        Func<PooledBinding, TRequest, CancellationToken, Task<TResponse>> handler) =>
        session.Handle(target, requestInfo, responseInfo, async (request, _, cancellationToken) =>
        {
            var instanceId = instanceOf(request);
            var binding = instances.Find(instanceId, replicaId)
                ?? throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not bound to this pool replica.");
            try
            {
                return await handler(binding, request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (PoolCallException or OperationCanceledException))
            {
                throw HostFaultMapping.ToCallException(exception);
            }
        });

    public static T Facade<T>(PooledBinding binding)
        where T : class =>
        binding.HostServices.TryGet<T>()
        ?? throw new PoolCallException(HostFaultCodes.FacadeNotGranted, $"The instance's host services hold no {typeof(T).Name}.");
}
