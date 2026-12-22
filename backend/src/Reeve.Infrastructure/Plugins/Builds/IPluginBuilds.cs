using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Plugins.Builds;

internal interface IPluginBuilds
{
    ValueTask<PluginBuild> OpenAsync(PluginBuildRef reference, CancellationToken cancellationToken);

    ValueTask<string> AssemblySha256Async(PluginBuildRef reference, CancellationToken cancellationToken);
}

internal sealed record PluginBuild(string Directory, string EntryPath, PluginFileList Files)
{
    public string AssemblySha256 => Files.Files.Single(file => string.Equals(file.Path, Files.EntryPath, StringComparison.Ordinal)).Sha256;
}
