using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Messages;

public sealed record PoolHello(string Build, string PoolId, Guid PoolReplicaId, int ProcessId);

public sealed record PoolHelloAck(bool Accepted, string HostBuild, string? Refusal, int HeartbeatSeconds);

public sealed record PoolRequest(long Id, string Target, JsonElement Payload, int? DeadlineMs, IReadOnlyDictionary<string, string>? Meta);

public sealed record PoolResponse(long Id, bool Ok, JsonElement? Payload, PoolError? Error);

public sealed record PoolError(string Code, string Message);

public sealed record PoolCancel(long Id);

public static class PoolRefusals
{
    public const string BuildMismatch = "build_mismatch";
    public const string HelloExpected = "hello_expected";
}
