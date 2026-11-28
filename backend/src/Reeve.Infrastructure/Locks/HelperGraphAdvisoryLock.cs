using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Locks;

internal static class HelperGraphAdvisoryLock
{
    internal const string Name = "HelperDependencyGraphWrite";

    internal static readonly long Key =
        BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(Name)));
}
