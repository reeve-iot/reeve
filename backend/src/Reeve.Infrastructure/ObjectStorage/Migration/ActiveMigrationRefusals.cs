using System.Runtime.CompilerServices;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal static class ActiveMigrationRefusals
{
    private static readonly ConditionalWeakTable<ObjectStorageMigrationInProgressException, object> Marked = new();

    internal static ObjectStorageMigrationInProgressException Create()
    {
        var refusal = new ObjectStorageMigrationInProgressException();
        Marked.Add(refusal, refusal);
        return refusal;
    }

    internal static bool IsActive(Exception exception) =>
        exception is ObjectStorageMigrationInProgressException refusal && Marked.TryGetValue(refusal, out _);
}
