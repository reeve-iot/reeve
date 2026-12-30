using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal abstract record PooledTypeLoad
{
    private PooledTypeLoad()
    {
    }

    public sealed record Loaded(string? Version, string? ArtifactSha256 = null) : PooledTypeLoad;

    public sealed record Behind : PooledTypeLoad;

    public sealed record Refused(string Text) : PooledTypeLoad;
}

internal sealed record PooledTypeBuild(string AssemblySha256, string FilesDigest, string EntryPath);

internal interface IPooledTypeBuilds
{
    PooledTypeLoad LoadOf(string pluginTypeId, string? installedVersion);

    Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class RegistryPooledTypeBuilds(
    PluginRegistry registry,
    IPluginBuilds builds,
    IInstalledPluginBuilds installed,
    IPoolAssignments assignments,
    Func<PoolHostObservers> observers,
    Func<IPooledTypeVerification> verification,
    Func<string, PluginBuildRef?> partsBuildOf) : IPooledTypeBuilds, IServedPluginBuilds
{
    public IReadOnlyList<PluginBuildRef> BuildsOf(string pluginTypeId, PoolReplicaId asking)
    {
        var candidates = verification().CandidatesOf(pluginTypeId, asking);
        return IsAssigned(pluginTypeId, asking)
            ? [.. new[]
                {
                    (registry.FindRegistered(pluginTypeId)?.Factory as PooledPluginFactory)?.Build,
                    partsBuildOf(pluginTypeId),
                }.OfType<PluginBuildRef>().Concat(candidates).Distinct()]
            : candidates;
    }

    public async Task<PluginBuildRef?> InstalledAsync(string pluginTypeId, PoolReplicaId asking, CancellationToken cancellationToken) =>
        observers().PoolOf(asking) is { } poolId ? await installed.FindAsync(pluginTypeId, poolId, cancellationToken).ConfigureAwait(false) : null;

    private bool IsAssigned(string pluginTypeId, PoolReplicaId asking) =>
        observers().PoolOf(asking) is { } poolId && string.Equals(assignments.PoolOf(pluginTypeId), poolId, StringComparison.Ordinal);

    public PooledTypeLoad LoadOf(string pluginTypeId, string? installedVersion) => registry.FindRegistered(pluginTypeId) switch
    {
        { Factory: PooledPluginFactory { Build: PluginBuildRef.InDirectory } } => new PooledTypeLoad.Loaded(null),
        { Factory: PooledPluginFactory { Build: PluginBuildRef.Artifact artifact } } registered => new PooledTypeLoad.Loaded(registered.Version, artifact.ArtifactSha256),
        { } => new PooledTypeLoad.Refused($"The plugin type '{pluginTypeId}' does not run in a pool."),
        null when registry.RefusalOf(pluginTypeId) is { } refusal => new PooledTypeLoad.Refused(refusal.Problem),
        null when installedVersion is null => new PooledTypeLoad.Refused($"The plugin type '{pluginTypeId}' is not installed."),
        null => new PooledTypeLoad.Behind(),
    };

    public async Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var factory = registry.FindRegistered(pluginTypeId)?.Factory as PooledPluginFactory
            ?? throw new InvalidOperationException($"The plugin type '{pluginTypeId}' is not loaded as a pooled type.");
        var sha = await builds.AssemblySha256Async(factory.Build, cancellationToken).ConfigureAwait(false);
        var list = (await builds.OpenAsync(factory.Build, cancellationToken).ConfigureAwait(false)).Files;
        return new PooledTypeBuild(sha, list.Digest, list.EntryPath);
    }
}
