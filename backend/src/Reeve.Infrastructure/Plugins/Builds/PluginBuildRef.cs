using Reeve.Application.Versioning;

namespace Reeve.Infrastructure.Plugins.Builds;

internal abstract record PluginBuildRef
{
    private PluginBuildRef()
    {
    }

    public sealed record InDirectory(string EntryPath) : PluginBuildRef;

    public sealed record Artifact(
        string PluginTypeId, string ArtifactSha256, Guid RepositoryId, string Version, string EntryRelativePath, string AssemblySha256) : PluginBuildRef;

    public static Artifact? OfManifest(
        string pluginTypeId, string? artifactSha256, Guid repositoryId, string version, string? manifestJson, IHostRuntimeVersion host) =>
        PluginArtifactStore.TryNormalizeDigest(artifactSha256, out var artifact)
        && PluginEntryResolver.ResolveManifest(manifestJson, host).Entry is PluginEntry.Resolved { Build: { } declared } entry
        && PluginArtifactStore.TryNormalizeDigest(declared.Sha256, out var assembly)
            ? new Artifact(pluginTypeId, artifact, repositoryId, version, entry.EntryPath, assembly)
            : null;
}
