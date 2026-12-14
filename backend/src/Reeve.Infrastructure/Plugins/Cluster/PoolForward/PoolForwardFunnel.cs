using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolForwardFunnel(IPoolForward forward, RemoteEntry entry, Action<RemoteKey> forget) : IPooledFunnel
{
    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        string owner,
        PoolCallClass callClass,
        CancellationToken cancellationToken)
    {
        var body = Write(request, requestInfo);
        JsonElement answer;
        try
        {
            answer = await forward.ForwardAsync(entry.Destination, target, body, deadline, cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code is PoolForwardCodes.Gone or PoolForwardCodes.NotHost)
        {
            forget(entry.Key);
            throw;
        }

        return Read(answer, responseInfo);
    }

    private static JsonElement Write<TRequest>(TRequest request, JsonTypeInfo<TRequest> requestInfo)
    {
        try
        {
            return JsonSerializer.SerializeToElement(request, requestInfo);
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The request of type {requestInfo.Type.Name} cannot be written.");
        }
    }

    private static TResponse Read<TResponse>(JsonElement answer, JsonTypeInfo<TResponse> responseInfo)
    {
        try
        {
            return answer.Deserialize(responseInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload does not fit the expected type.");
        }
    }
}
