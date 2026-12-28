using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal interface ICopiedObjectStorage
{
    Task<bool> CopyToAsync(string key, Stream destination, CancellationToken ct);
}

internal static class CopiedObjectStorageExtensions
{
    public static async Task<bool> CopyToAsync(this IObjectStorage storage, string key, Stream destination, CancellationToken ct)
    {
        if (storage is ICopiedObjectStorage copied)
        {
            return await copied.CopyToAsync(key, destination, ct).ConfigureAwait(false);
        }

        var source = await storage.OpenReadAsync(key, ct).ConfigureAwait(false);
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
}
