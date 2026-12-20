using Orleans.Storage;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

internal sealed class PoolOpaqueStorageSerializer : IGrainStorageSerializer
{
    public BinaryData Serialize<T>(T? input) => input is PoolOpaqueState state
        ? BinaryData.FromBytes(state.Payload)
        : throw new NotSupportedException("A pool's grain state travels as opaque bytes.");

    public T Deserialize<T>(BinaryData input) => typeof(T) == typeof(PoolOpaqueState)
        ? (T)(object)new PoolOpaqueState { Payload = input.ToArray() }
        : throw new NotSupportedException("A pool's grain state travels as opaque bytes.");
}
