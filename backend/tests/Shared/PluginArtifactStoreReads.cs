using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginArtifactStoreReads
{
    public static async Task<byte[]?> GetAsync(this IPluginArtifactStore store, string digest, CancellationToken cancellationToken = default)
    {
        using var content = new MemoryStream();
        return await store.CopyToAsync(digest, content, cancellationToken) ? content.ToArray() : null;
    }
}
