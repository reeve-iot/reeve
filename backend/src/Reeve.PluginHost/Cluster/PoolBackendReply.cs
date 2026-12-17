using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Cluster;

public abstract record PoolBackendReply
{
    private PoolBackendReply()
    {
    }

    public abstract byte[] Body { get; }

    public abstract Succeeded RequireSucceeded(Func<Conflicted, Exception> refuse);

    public T Read<T>(JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(Body, typeInfo) ?? throw new PoolBackendException("The backend answered with an empty body.");

    public sealed record Succeeded(byte[] Content) : PoolBackendReply
    {
        public override byte[] Body => Content;

        public override Succeeded RequireSucceeded(Func<Conflicted, Exception> refuse) => this;
    }

    public sealed record Conflicted(byte[] Content) : PoolBackendReply
    {
        public override byte[] Body => Content;

        public override Succeeded RequireSucceeded(Func<Conflicted, Exception> refuse) => throw refuse(this);
    }
}
