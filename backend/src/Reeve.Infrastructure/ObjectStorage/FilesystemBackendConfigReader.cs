using Reeve.Infrastructure.ObjectStorage.Providers;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class FilesystemBackendConfigReader
{
    private readonly string? _providerName;
    private readonly ObjectStorageProviderCatalog? _catalog;
    private readonly string? _fixedRootPath;

    public FilesystemBackendConfigReader(string providerName, ObjectStorageProviderCatalog catalog)
    {
        _providerName = providerName ?? throw new ArgumentNullException(nameof(providerName));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    internal FilesystemBackendConfigReader(string rootPath)
    {
        _fixedRootPath = rootPath ?? throw new ArgumentNullException(nameof(rootPath));
    }

    public string GetRootPath()
    {
        if (_fixedRootPath is not null)
        {
            return _fixedRootPath;
        }

        var provider = _catalog!.Find(_providerName!);
        if (provider is not { Kind: ObjectStorageProviderKind.Filesystem } || string.IsNullOrWhiteSpace(provider.RootPath))
        {
            throw new InvalidOperationException($"Filesystem object storage provider '{_providerName}' has no root path.");
        }

        return provider.RootPath;
    }
}
