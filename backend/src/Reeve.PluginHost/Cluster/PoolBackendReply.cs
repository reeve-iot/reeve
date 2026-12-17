using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Cluster;

public abstract record PoolBackendReply(byte[] Body)
{
    public sealed record Succeeded(byte[] Body) : PoolBackendReply(Body);

    public sealed record Conflicted(byte[] Body) : PoolBackendReply(Body);

    public T Read<T>(JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(Body, typeInfo) ?? throw new PoolBackendException("The backend answered with an empty body.");
}
