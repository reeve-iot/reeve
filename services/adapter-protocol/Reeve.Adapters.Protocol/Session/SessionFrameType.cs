using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Adapters.Protocol.Session;

/// <summary>The frame discriminator for the WS workload-gateway session protocol. Serialized as a camelCase
/// <b>string</b>, never an integer ordinal, so the contract survives enum reordering.</summary>
[JsonConverter(typeof(CamelCaseSessionFrameTypeConverter))]
public enum SessionFrameType
{
    /// <summary>Client → server, first frame after connect: identity + protocol range + specHash echo.</summary>
    Hello,

    /// <summary>Server → client: HELLO accepted; may carry negotiated protocol / heartbeat / session id.</summary>
    HelloAck,

    /// <summary>Either direction: liveness keepalive sent every <c>heartbeatSeconds</c>.</summary>
    Heartbeat,

    /// <summary>Either direction: acknowledges a previously received frame by its <c>messageId</c> (at-least-once delivery).</summary>
    Ack,

    /// <summary>Client → server: full-state bundle pushed after (re)connect before incremental frames (snapshot-on-reconnect).</summary>
    Snapshot,

    /// <summary>Client → server: an incremental payload (device state, discovery, or health) reusing existing payload models verbatim.</summary>
    Data,

    /// <summary>Server → client: a control command targeting the adapter.</summary>
    Command,

    /// <summary>Client → server: the response to a previously issued command.</summary>
    CommandResponse,

    /// <summary>Server → client: re-present credentials without dropping the socket (near-expiry).</summary>
    Reauth,

    /// <summary>Either direction: orderly session termination with an optional reason.</summary>
    Close,

    /// <summary>Either direction: a protocol-level error notification (e.g. rejected HELLO) that need not close the socket.</summary>
    Error
}

internal sealed class CamelCaseSessionFrameTypeConverter()
    : JsonStringEnumConverter<SessionFrameType>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);
