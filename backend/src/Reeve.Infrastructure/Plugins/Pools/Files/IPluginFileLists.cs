using Reeve.Infrastructure.Plugins.Builds;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal interface IPluginFileLists
{
    ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken);
}

internal sealed record PluginFileList(string Digest, string EntryPath, IReadOnlyList<PluginListedFile> Files);

internal sealed record PluginListedFile(string Path, long Size, string Sha256, string FullPath);

internal interface IServedPluginBuilds
{
    IReadOnlyList<PluginBuildRef> BuildsOf(string pluginTypeId, PoolReplicaId asking);

    Task<PluginBuildRef?> InstalledAsync(string pluginTypeId, PoolReplicaId asking, CancellationToken cancellationToken);
}
