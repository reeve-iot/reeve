using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PluginAssemblyHashes : IPluginAssemblyHashes
{
    private readonly ILogger<PluginAssemblyHashes> logger;
    private readonly Func<string, CancellationToken, Task<string>> compute;
    private readonly ConcurrentDictionary<string, Hashed> hashed = new(PathComparer());

    public PluginAssemblyHashes(ILogger<PluginAssemblyHashes> logger)
        : this(logger, PluginAssemblyShaHasher.ComputeAsync)
    {
    }

    internal PluginAssemblyHashes(ILogger<PluginAssemblyHashes> logger, Func<string, CancellationToken, Task<string>> compute)
    {
        this.logger = logger;
        this.compute = compute;
    }

    public async ValueTask<string> OfAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(assemblyPath);
        try
        {
            var file = new FileInfo(fullPath);
            var length = file.Length;
            var written = file.LastWriteTimeUtc;
            if (hashed.TryGetValue(fullPath, out var known) && known.Length == length && known.Written == written)
            {
                return known.Sha256;
            }

            var sha256 = await compute(fullPath, cancellationToken).ConfigureAwait(false);
            hashed[fullPath] = new Hashed(length, written, sha256);
            return sha256;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The assembly '{AssemblyPath}' cannot be read.", fullPath);
            throw new PooledPluginCallException(
                PluginCallCodes.AssemblyNotLoadable,
                $"The assembly '{Path.GetFileName(fullPath)}' of the plugin cannot be read.");
        }
    }

    private static StringComparer PathComparer() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Hashed(long Length, DateTime Written, string Sha256);
}
