using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record LoadedPooledType(string? Version);

internal sealed record PooledTypeBuild(string AssemblySha256, string FilesDigest, string EntryPath);

internal interface IPooledTypeBuilds
{
    LoadedPooledType? Loaded(string pluginTypeId);

    Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class RegistryPooledTypeBuilds(PluginRegistry registry, IPluginAssemblyHashes hashes, IPluginFileLists lists) : IPooledTypeBuilds, IPooledTypePaths
{
    public string? PathOf(string pluginTypeId) => (registry.FindRegistered(pluginTypeId)?.Factory as PooledPluginFactory)?.AssemblyPath;

    public LoadedPooledType? Loaded(string pluginTypeId) =>
        registry.FindRegistered(pluginTypeId) is { Factory: PooledPluginFactory } registered ? new LoadedPooledType(registered.Version) : null;

    public async Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var factory = registry.FindRegistered(pluginTypeId)?.Factory as PooledPluginFactory
            ?? throw new InvalidOperationException($"The plugin type '{pluginTypeId}' is not loaded as a pooled type.");
        var sha = await hashes.OfAsync(factory.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var list = await lists.OfAsync(factory.AssemblyPath, cancellationToken).ConfigureAwait(false);
        return new PooledTypeBuild(sha, list.Digest, list.EntryPath);
    }
}
