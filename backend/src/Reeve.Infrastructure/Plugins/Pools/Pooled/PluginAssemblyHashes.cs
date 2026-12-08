using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PluginAssemblyHashes : IPluginAssemblyHashes
{
    private readonly ILogger<PluginAssemblyHashes> logger;
    private readonly PluginFileHashCache cache;

    public PluginAssemblyHashes(ILogger<PluginAssemblyHashes> logger)
        : this(logger, new PluginFileHashCache())
    {
    }

    public PluginAssemblyHashes(ILogger<PluginAssemblyHashes> logger, PluginFileHashCache cache)
    {
        this.logger = logger;
        this.cache = cache;
    }

    internal PluginAssemblyHashes(ILogger<PluginAssemblyHashes> logger, Func<string, CancellationToken, Task<string>> compute)
        : this(logger, new PluginFileHashCache(compute))
    {
    }

    public async ValueTask<string> OfAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(assemblyPath);
        try
        {
            return (await cache.OfAsync(fullPath, cancellationToken).ConfigureAwait(false)).Sha256;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The assembly '{AssemblyPath}' cannot be read.", fullPath);
            throw new PooledPluginCallException(
                PluginCallCodes.AssemblyNotLoadable,
                $"The assembly '{Path.GetFileName(fullPath)}' of the plugin cannot be read.");
        }
    }
}
