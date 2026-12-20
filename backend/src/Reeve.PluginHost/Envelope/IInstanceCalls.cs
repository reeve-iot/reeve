using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Orleans;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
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

internal sealed class GrainInstanceCalls(IGrainFactory grains, TimeProvider clock) : IInstanceCalls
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
        var grain = grains.GetGrain<IPluginInstanceGrain>(instanceId);
        var result = await EnvelopeSend.RunAsync(token => grain.Call(call, token), deadline, clock, cancellationToken).ConfigureAwait(false);
        return Deserialize(Settle(result, instanceId), responseInfo);
    }

    private static ReadOnlyMemory<byte> Settle(CallResult result, Guid instanceId) => result switch
    {
        CallResult.Ok ok => ok.Payload,
        CallResult.Failed failed => throw PoolCallException.Cut(failed.Fault.Code, failed.Fault.Message, failed.Fault.Data),
        CallResult.NotRunning => throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool."),
        CallResult.Unreachable => throw new PoolCallException(PoolCallCodes.SessionEnded, $"The instance {instanceId:N} could not be reached; the call was not sent."),
        CallResult.Unconfirmed => throw new PoolCallException(PoolCallCodes.DeadlineExceeded, $"The call was sent to the instance {instanceId:N} and was not answered in time; whether it took effect is not known."),
        _ => throw new InvalidOperationException($"The call result {result.GetType().Name} is not a known case."),
    };

    private static TResponse Deserialize<TResponse>(ReadOnlyMemory<byte> payload, JsonTypeInfo<TResponse> responseInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(payload.Span, responseInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload does not fit the expected type.");
        }
    }
}
