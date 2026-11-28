using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class RegisteredBackendCapProvider : IObjectStorageBackendCapProvider
{
    private readonly BackendCapReader _capReader;
    private readonly Func<string, long?> _defaultCapOf;

    public RegisteredBackendCapProvider(BackendCapReader capReader, IEnumerable<string> registeredBackendNames)
    {
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        ArgumentNullException.ThrowIfNull(registeredBackendNames);
        var registered = new HashSet<string>(registeredBackendNames, StringComparer.Ordinal);
        _defaultCapOf = name => registered.Contains(name) ? ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes : null;
    }

    public RegisteredBackendCapProvider(BackendCapReader capReader, ObjectStorageProviderCatalog catalog)
    {
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        ArgumentNullException.ThrowIfNull(catalog);
        _defaultCapOf = name => catalog.Find(name)?.Kind switch
        {
            ObjectStorageProviderKind.Database => ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes,
            ObjectStorageProviderKind.Filesystem => ObjectStorageLimitDefaults.DefaultFsMaxObjectSizeBytes,
            ObjectStorageProviderKind.S3 => ObjectStorageLimitDefaults.DefaultS3MaxObjectSizeBytes,
            _ => null,
        };
    }

    public long? GetMaxObjectSizeBytes(string backendName)
    {
        if (string.IsNullOrEmpty(backendName) || _defaultCapOf(backendName) is not { } fallback)
        {
            return null;
        }

        return _capReader.GetCap(backendName, fallback);
    }
}
