using Reeve.Infrastructure.ObjectStorage.Providers;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class S3BackendConfigReader
{
    private readonly string? _providerName;
    private readonly ObjectStorageProviderCatalog? _catalog;
    private readonly S3ConnectionConfig? _fixedConfig;

    public S3BackendConfigReader(string providerName, ObjectStorageProviderCatalog catalog)
    {
        _providerName = providerName ?? throw new ArgumentNullException(nameof(providerName));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    internal S3BackendConfigReader(S3ConnectionConfig config)
    {
        _fixedConfig = config ?? throw new ArgumentNullException(nameof(config));
    }

    public S3ConnectionConfig GetConfig()
    {
        if (_fixedConfig is not null)
        {
            return _fixedConfig;
        }

        var provider = _catalog!.Find(_providerName!);
        if (provider is not { Kind: ObjectStorageProviderKind.S3 } || string.IsNullOrWhiteSpace(provider.Bucket))
        {
            throw new InvalidOperationException($"S3 object storage provider '{_providerName}' has no definition.");
        }

        return new S3ConnectionConfig(
            Endpoint: string.IsNullOrWhiteSpace(provider.Endpoint) ? null : provider.Endpoint,
            Region: string.IsNullOrWhiteSpace(provider.Region) ? "us-east-1" : provider.Region,
            Bucket: provider.Bucket,
            AccessKey: provider.AccessKey ?? string.Empty,
            SecretKey: provider.SecretKey ?? string.Empty,
            Prefix: provider.Prefix ?? string.Empty,
            ForcePathStyle: provider.ForcePathStyle);
    }
}

internal sealed record S3ConnectionConfig(
    string? Endpoint,
    string Region,
    string Bucket,
    string AccessKey,
    string SecretKey,
    string Prefix,
    bool ForcePathStyle);
