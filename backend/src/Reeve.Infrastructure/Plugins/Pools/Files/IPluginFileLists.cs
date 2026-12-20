namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal interface IPluginFileLists
{
    ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken);
}

internal sealed record PluginFileList(string Digest, string EntryPath, IReadOnlyList<PluginListedFile> Files);

internal sealed record PluginListedFile(string Path, long Size, string Sha256, string FullPath);

internal interface IPooledTypePaths
{
    IReadOnlyList<string> PathsOf(string pluginTypeId, PoolReplicaId asking);
}
