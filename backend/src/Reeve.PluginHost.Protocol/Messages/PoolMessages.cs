using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Messages;

public sealed record PoolHello([property: JsonRequired] string Build, [property: JsonRequired] string PoolId, [property: JsonRequired] Guid PoolReplicaId, [property: JsonRequired] int ProcessId);

public sealed record PoolHelloAck([property: JsonRequired] bool Accepted, [property: JsonRequired] string HostBuild, string? Refusal, [property: JsonRequired] int HeartbeatSeconds);

public sealed record PoolRequest([property: JsonRequired] long Id, [property: JsonRequired] string Target, [property: JsonRequired] JsonElement Payload, int? DeadlineMs, IReadOnlyDictionary<string, string>? Meta);

public sealed record PoolResponse([property: JsonRequired] long Id, [property: JsonRequired] bool Ok, JsonElement? Payload, PoolError? Error);

public sealed record PoolError([property: JsonRequired] string Code, [property: JsonRequired] string Message, IReadOnlyDictionary<string, string>? Data = null);

public sealed record PoolCancel([property: JsonRequired] long Id);

public static class PoolRefusals
{
    public const string BuildMismatch = "build_mismatch";
    public const string HelloExpected = "hello_expected";
    public const string HandshakeTimeout = "handshake_timeout";
    public const string HandshakeClosed = "handshake_closed";
    public const string HelloAckExpected = "hello_ack_expected";
    public const string ReplicaUnexpected = "replica_unexpected";
    public const string PoolAlreadyConnected = "pool_already_connected";
    public const string PoolUnexpected = "pool_unexpected";
    public const string BackendStopping = "backend_stopping";
    public const string PoolHostedElsewhere = "pool_hosted_elsewhere";
    public const string BackendNotServing = "backend_not_serving";
    public const string HostSlotUnknown = "host_slot_unknown";
}
