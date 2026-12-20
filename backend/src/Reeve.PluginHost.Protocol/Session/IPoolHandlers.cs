using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public interface IPoolHandlers
{
    CancellationToken Ended { get; }

    void Handle(string target, PoolRequestHandler handler);
}

public static class PoolHandlersExtensions
{
    public static void Handle<TRequest, TResponse>(
        this IPoolHandlers handlers,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<TRequest, PoolRequestContext, CancellationToken, Task<TResponse>> handler) =>
        handlers.Handle(target, async (context, payload, cancellationToken) =>
        {
            var request = DeserializeRequest(payload, requestInfo);
            var response = await handler(request, context, cancellationToken).ConfigureAwait(false);
            try
            {
                return JsonSerializer.SerializeToElement(response, responseInfo);
            }
            catch (JsonException exception)
            {
                throw PoolPayloadFaults.Unwritable(PoolCallCodes.MalformedResponse, "response", responseInfo.Type, exception);
            }
        });

    private static TRequest DeserializeRequest<TRequest>(JsonElement payload, JsonTypeInfo<TRequest> requestInfo)
    {
        try
        {
            return payload.Deserialize(requestInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedRequest, "The request payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, "The request payload does not fit the expected type.");
        }
    }
}

public static class PoolPayloadFaults
{
    public static PoolCallException Unwritable(string code, string kind, Type type, JsonException exception) =>
        new(code, PoolCallLimits.CutMessage($"The {kind} of type {type.Name} cannot be written at {exception.Path ?? "$"}: {exception.Message}"));
}
