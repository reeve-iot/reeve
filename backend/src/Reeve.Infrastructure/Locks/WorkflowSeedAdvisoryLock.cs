using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Locks;

internal static class WorkflowSeedAdvisoryLock
{
    internal const string Name = "DemoContentBuilder_WorkflowSeed";

    internal static readonly long Key =
        BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(Name)));
}
