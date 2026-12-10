using System.Text;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintCacheBlobs(IObjectStorageProvider objectStorageProvider)
{
    public static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    public IObjectStorage Storage => objectStorageProvider.ForCore("blueprint-cache");

    public async Task<string?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var bytes = await Storage.GetBytesAsync(key, cancellationToken);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    public async Task WriteAsync(string key, string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await Storage.PutBytesAsync(key, bytes, options: null, cancellationToken);
    }

    public async Task<BlueprintManifestEntry?> ReadManifestAsync(string key, CancellationToken cancellationToken)
    {
        var manifestJson = await ReadAsync(key, cancellationToken);
        return manifestJson == null ? null : ParseManifest(manifestJson);
    }

    private static BlueprintManifestEntry? ParseManifest(string manifestJson)
    {
        try
        {
            return JsonSerializer.Deserialize<BlueprintManifestEntry>(manifestJson, CaseInsensitiveJson);
        }
        catch
        {
            return null;
        }
    }
}
