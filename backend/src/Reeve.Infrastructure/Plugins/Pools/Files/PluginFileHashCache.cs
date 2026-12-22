using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal sealed class PluginFileHashCache
{
    private readonly Func<string, CancellationToken, Task<string>> compute;
    private readonly ConcurrentDictionary<string, Hashed> hashed = new(PathComparer());

    public PluginFileHashCache()
        : this(PluginAssemblyShaHasher.ComputeAsync)
    {
    }

    internal PluginFileHashCache(Func<string, CancellationToken, Task<string>> compute)
    {
        this.compute = compute;
    }

    public async ValueTask<(long Length, string Sha256)> OfAsync(string fullPath, CancellationToken cancellationToken)
    {
        var info = new FileInfo(fullPath);
        var length = info.Length;
        var written = info.LastWriteTimeUtc;
        if (hashed.TryGetValue(fullPath, out var known) && known.Length == length && known.Written == written)
            return (length, known.Sha256);

        var sha256 = await compute(fullPath, cancellationToken).ConfigureAwait(false);
        hashed[fullPath] = new Hashed(length, written, sha256);
        return (length, sha256);
    }

    private static StringComparer PathComparer() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Hashed(long Length, DateTime Written, string Sha256);
}
