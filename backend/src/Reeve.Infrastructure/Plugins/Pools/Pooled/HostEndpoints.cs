using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class HostEndpoints(PooledInstances instances, ILogger<HostEndpoints> logger)
{
    public void Handle<TRequest, TResponse>(
        PoolSession session,
        PoolReplicaId replicaId,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<TRequest, Guid> instanceOf,
        Func<PooledBinding, TRequest, CancellationToken, Task<TResponse>> handler,
        Func<Exception, PoolCallException?>? faultOf = null) =>
        session.Handle(target, requestInfo, responseInfo, async (request, _, cancellationToken) =>
        {
            var instanceId = instanceOf(request);
            var binding = instances.Find(instanceId, replicaId);
            if (binding is null)
            {
                LogInstanceUnknown(logger, target, instanceId);
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not bound to this pool replica.");
            }

            try
            {
                return await handler(binding, request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not PoolCallException && !cancellationToken.IsCancellationRequested)
            {
                var fault = faultOf?.Invoke(exception) ?? HostFaultMapping.ToCallException(exception);
                if (fault.Code == HostFaultCodes.HostFailed)
                {
                    LogFacadeFailed(logger, exception, target, instanceId);
                }

                throw fault;
            }
        });

    public static T Facade<T>(PooledBinding binding)
        where T : class =>
        binding.HostServices.TryGet<T>()
        ?? throw new PoolCallException(HostFaultCodes.FacadeNotGranted, $"The instance's host services hold no {typeof(T).Name}.");

    [LoggerMessage(Level = LogLevel.Debug, Message = "The host call {Target} was refused for the instance {InstanceId:N}, which is not bound to this pool replica.")]
    private static partial void LogInstanceUnknown(ILogger logger, string target, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The host facade behind {Target} failed for the plugin instance {InstanceId:N}.")]
    private static partial void LogFacadeFailed(ILogger logger, Exception exception, string target, Guid instanceId);
}
