using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed record PoolPingResponse([property: JsonRequired] int ProcessId, [property: JsonRequired] string Build);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PoolPingResponse))]
public sealed partial class PoolPingJson : JsonSerializerContext;
