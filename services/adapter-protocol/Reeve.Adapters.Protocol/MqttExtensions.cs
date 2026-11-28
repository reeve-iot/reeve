using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Packets;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol;

/// <summary>The MQTT transport. It stays reflection-bound; a trim- or AOT-safe adapter uses the session plane.</summary>
public static class MqttExtensions
{
    [RequiresUnreferencedCode(SessionProtocol.ReflectionSeamMessage)]
    [RequiresDynamicCode(SessionProtocol.ReflectionSeamMessage)]
    public static MqttApplicationMessageBuilder WithAdapterPayload<T>(
        this MqttApplicationMessageBuilder builder,
        T payload,
        string? traceParent = null,
        string? traceState = null)
    {
        var json = JsonSerializer.Serialize(payload, AdapterProtocolJson.Info<T>());
        builder.WithPayload(json);

        if (!string.IsNullOrEmpty(traceParent))
            builder.WithUserProperty("traceparent", Utf8(traceParent));
        if (!string.IsNullOrEmpty(traceState))
            builder.WithUserProperty("tracestate", Utf8(traceState));

        return builder;
    }

    [RequiresUnreferencedCode(SessionProtocol.ReflectionSeamMessage)]
    [RequiresDynamicCode(SessionProtocol.ReflectionSeamMessage)]
    public static AdapterEnvelope<T>? ToAdapterEnvelope<T>(this MqttApplicationMessage message)
    {
        var payloadJson = message.ConvertPayloadToString();
        if (string.IsNullOrEmpty(payloadJson)) return null;

        var payload = JsonSerializer.Deserialize(payloadJson, AdapterProtocolJson.Info<T>());
        if (payload == null) return null;

        string? traceParent = null;
        string? traceState = null;

        if (message.UserProperties != null)
        {
            foreach (var prop in message.UserProperties)
            {
                if (prop.Name == "traceparent") traceParent = prop.ReadValueAsString();
                else if (prop.Name == "tracestate") traceState = prop.ReadValueAsString();
            }
        }

        return new AdapterEnvelope<T>(payload, traceParent, traceState);
    }

    private static ReadOnlyMemory<byte> Utf8(string value) => Encoding.UTF8.GetBytes(value);
}
