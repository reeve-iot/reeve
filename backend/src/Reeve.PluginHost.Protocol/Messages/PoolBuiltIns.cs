using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Messages;

public static class PoolTargets
{
    public const string Ping = "pool.ping";
    public const string Shutdown = "pool.shutdown";
}

public sealed record PoolPingResponse([property: JsonRequired] int ProcessId, [property: JsonRequired] string Build);

public sealed record PoolEmpty();

public sealed record PoolShutdown(string? Reason = null);
