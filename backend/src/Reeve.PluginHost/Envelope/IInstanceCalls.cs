using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Orleans;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal interface IInstanceCalls
{
    Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken);
}

internal sealed class GrainInstanceCalls(IGrainFactory grains) : IInstanceCalls
{
    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken)
    {
        var call = new PoolCall(target, JsonSerializer.SerializeToUtf8Bytes(request, requestInfo), null, deadline);
        var result = await grains.GetGrain<IPluginInstanceGrain>(instanceId).Call(call, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            CallResult.Ok ok => JsonSerializer.Deserialize(ok.Payload.Span, responseInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The instance {instanceId:N} answered {target} with an empty payload."),
            CallResult.Failed failed => throw new PoolCallException(failed.Fault.Code, failed.Fault.Message, failed.Fault.Data),
            CallResult.NotRunning => throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool."),
            CallResult.Unreachable => throw new PoolCallException(PluginCallCodes.PluginFailed, $"The instance {instanceId:N} could not be reached."),
            CallResult.Unconfirmed => throw new PoolCallException(PluginCallCodes.PluginFailed, $"The instance {instanceId:N} did not confirm the call {target}."),
            _ => throw new InvalidOperationException($"The call result {result.GetType().Name} is not a known case."),
        };
    }
}
