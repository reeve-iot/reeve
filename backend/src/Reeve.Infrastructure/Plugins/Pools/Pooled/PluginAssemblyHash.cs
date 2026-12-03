using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PluginAssemblyHash
{
    public static async Task<string> ComputeAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        try
        {
            return await PluginAssemblyShaHasher.ComputeAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PooledPluginCallException(
                PluginCallCodes.AssemblyNotLoadable,
                $"The assembly {assemblyPath} cannot be read: {exception.Message}");
        }
    }
}
