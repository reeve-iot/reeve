using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.Testing;

public sealed class TestPluginArtifactStore(
    long maxArtifactBytes = ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes) : IPluginArtifactStore
{
    private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

    private readonly Dictionary<string, DateTimeOffset> writtenAtUtc = new(StringComparer.Ordinal);

    public long MaxArtifactBytes { get; } = maxArtifactBytes;

    public Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default)
    {
        objects[PluginArtifactStore.KeyFor(digest)] = content;
        writtenAtUtc[PluginArtifactStore.KeyFor(digest)] = DateTimeOffset.UtcNow;
        return Task.CompletedTask;
    }

    public async Task<bool> CopyToAsync(string digest, Stream destination, CancellationToken cancellationToken = default)
    {
        if (!objects.TryGetValue(PluginArtifactStore.KeyFor(digest), out var content))
        {
            return false;
        }

        await destination.WriteAsync(content, cancellationToken);
        return true;
    }

    public Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default)
        => Task.FromResult(writtenAtUtc.TryGetValue(PluginArtifactStore.KeyFor(digest), out var when)
            ? when
            : (DateTimeOffset?)null);

    public Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default)
    {
        writtenAtUtc.Remove(PluginArtifactStore.KeyFor(digest));
        return Task.FromResult(objects.Remove(PluginArtifactStore.KeyFor(digest)));
    }

    public void SetLastWrittenUtc(string digest, DateTimeOffset whenUtc)
        => writtenAtUtc[PluginArtifactStore.KeyFor(digest)] = whenUtc;
}
