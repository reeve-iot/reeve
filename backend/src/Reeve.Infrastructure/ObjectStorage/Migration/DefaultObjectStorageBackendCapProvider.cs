using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class DefaultObjectStorageBackendCapProvider : IObjectStorageBackendCapProvider
{
    private readonly IReadOnlySet<string> _registeredBackends;

    public DefaultObjectStorageBackendCapProvider(IEnumerable<string> registeredBackends)
    {
        ArgumentNullException.ThrowIfNull(registeredBackends);
        _registeredBackends = new HashSet<string>(registeredBackends, StringComparer.Ordinal);
    }

    public long? GetMaxObjectSizeBytes(string backendName)
    {
        if (string.IsNullOrEmpty(backendName) || !_registeredBackends.Contains(backendName))
        {
            return null;
        }

        return ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes;
    }
}
