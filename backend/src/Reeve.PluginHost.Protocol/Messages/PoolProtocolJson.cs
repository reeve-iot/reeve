using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Messages;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true, Converters = [typeof(PoolBase64UrlBytesConverter)])]
[JsonSerializable(typeof(PoolHello))]
[JsonSerializable(typeof(PoolHelloAck))]
[JsonSerializable(typeof(PoolRequest))]
[JsonSerializable(typeof(PoolResponse))]
[JsonSerializable(typeof(PoolCancel))]
[JsonSerializable(typeof(PoolPingResponse))]
[JsonSerializable(typeof(PoolEmpty))]
[JsonSerializable(typeof(PoolShutdown))]
public sealed partial class PoolProtocolJson : JsonSerializerContext
{
    public static PoolFrame ToFrame<T>(PoolFrameKind kind, T message, JsonTypeInfo<T> typeInfo) =>
        new(kind, JsonSerializer.SerializeToUtf8Bytes(message, typeInfo));

    public static T FromFrame<T>(PoolFrame frame, JsonTypeInfo<T> typeInfo)
    {
        T? message;
        try
        {
            message = JsonSerializer.Deserialize(frame.Payload.Span, typeInfo);
        }
        catch (JsonException exception)
        {
            throw new PoolProtocolException("frame_payload_invalid", exception.Message);
        }

        return message ?? throw new PoolProtocolException("frame_payload_invalid", "The frame payload is the JSON literal null.");
    }
}
