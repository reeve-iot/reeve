using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.PluginHost.Envelope;

internal static class ReplicaChoice
{
    public static T? For<T>(Guid instanceId, IEnumerable<T> replicas, Func<T, string> idOf)
        where T : class =>
        replicas.MaxBy(replica => Weight(instanceId, idOf(replica)));

    private static ulong Weight(Guid instanceId, string replicaId) =>
        BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData([.. instanceId.ToByteArray(), .. Encoding.UTF8.GetBytes(replicaId)]));
}
