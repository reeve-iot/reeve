using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal abstract record PooledTypeLoad
{
    private PooledTypeLoad()
    {
    }

    public sealed record Loaded(string? Version) : PooledTypeLoad;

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
    IPluginAssemblyHashes hashes,
    IPluginFileLists lists,
    Func<PluginRuntimeRecords> records,
    IPoolAssignments assignments,
    Func<PoolHostObservers> observers,
    Func<IPoolReplicas> replicas,
    Func<IPooledTypeVerification> verification,
    Func<string, string?> partsPathOf) : IPooledTypeBuilds, IPooledTypePaths
{
    public IReadOnlyList<string> PathsOf(string pluginTypeId, PoolReplicaId asking) =>
        ((observers().PoolOf(asking) ?? replicas().Find(asking)?.PoolId) is { } poolId && string.Equals(assignments.PoolOf(pluginTypeId), poolId, StringComparison.Ordinal))
        || verification().IsVerifying(asking, pluginTypeId)
            ? [.. new[] { (registry.FindRegistered(pluginTypeId)?.Factory as PooledPluginFactory)?.AssemblyPath, partsPathOf(pluginTypeId) }.OfType<string>().Distinct(StringComparer.Ordinal)]
            : [];

    public PooledTypeLoad LoadOf(string pluginTypeId, string? installedVersion) => registry.FindRegistered(pluginTypeId) switch
    {
        { Factory: PooledPluginFactory } registered => new PooledTypeLoad.Loaded(registered.Version),
        { } => new PooledTypeLoad.Refused($"The plugin type '{pluginTypeId}' does not run in a pool."),
        null => RefusalRecorded(pluginTypeId, installedVersion) is { } text ? new PooledTypeLoad.Refused(text) : new PooledTypeLoad.Behind(),
    };

    private string? RefusalRecorded(string pluginTypeId, string? installedVersion) =>
        installedVersion is not null
        && records().Read(pluginTypeId).Occurrences
            .Where(occurrence => occurrence.Key.Subject is FaultSubject.Registration
                && string.Equals(occurrence.Key.Version, installedVersion, StringComparison.Ordinal)
                && NativePluginRefusals.CodeOf(occurrence.LatestReason) is not null)
            .MaxBy(occurrence => occurrence.LatestSequence) is { } latest
            ? NativePluginRefusals.ProblemOf(latest.LatestReason)
            : null;

    public async Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var factory = registry.FindRegistered(pluginTypeId)?.Factory as PooledPluginFactory
            ?? throw new InvalidOperationException($"The plugin type '{pluginTypeId}' is not loaded as a pooled type.");
        var sha = await hashes.OfAsync(factory.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var list = await lists.OfAsync(factory.AssemblyPath, cancellationToken).ConfigureAwait(false);
        return new PooledTypeBuild(sha, list.Digest, list.EntryPath);
    }
}
