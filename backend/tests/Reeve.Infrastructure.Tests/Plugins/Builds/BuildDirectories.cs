using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class BuildDirectories : IPluginBuilds
{
    private readonly Dictionary<string, string> directories = new(StringComparer.Ordinal);

    public string this[string artifactSha256]
    {
        set => directories[artifactSha256] = value;
    }

    public void Lose(string artifactSha256) => directories.Remove(artifactSha256);

    public ValueTask<PluginBuild> OpenAsync(PluginBuildRef reference, CancellationToken cancellationToken)
    {
        var artifact = (PluginBuildRef.Artifact)reference;
        if (!directories.TryGetValue(artifact.ArtifactSha256, out var directory))
        {
            throw new PluginFilesUnreadableException($"The files of the plugin '{artifact.PluginTypeId}' are not available.");
        }

        var entry = Path.Combine(directory, artifact.EntryRelativePath);
        return ValueTask.FromResult(new PluginBuild(directory, entry, new PluginFileList(artifact.ArtifactSha256, artifact.EntryRelativePath, [])));
    }

    public ValueTask<string> AssemblySha256Async(PluginBuildRef reference, CancellationToken cancellationToken) =>
        ValueTask.FromResult(((PluginBuildRef.Artifact)reference).AssemblySha256);
}
