using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal interface IObjectStorageBackend
{
    string Name { get; }

    long MaxObjectSizeBytes { get; }

    Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct);

    Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct);

    async Task<bool> CopyToAsync(string ns, string key, Stream destination, CancellationToken ct)
    {
        var source = await OpenReadAsync(ns, key, ct).ConfigureAwait(false);
        if (source is null)
        {
            return false;
        }

        await using (source.ConfigureAwait(false))
        {
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
        }

        return true;
    }

    Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct);

    Task<bool> DeleteAsync(string ns, string key, CancellationToken ct);

    IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(string? ns = null, CancellationToken ct = default);
}
