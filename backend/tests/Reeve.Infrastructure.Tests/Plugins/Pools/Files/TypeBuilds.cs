using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

internal sealed class TypeBuilds : IServedPluginBuilds
{
    public Dictionary<string, List<PluginBuildRef>> Of { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, PluginBuildRef> Installed { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<PoolReplicaId> Barred { get; } = [];

    public void Add(string pluginTypeId, string path)
    {
        if (!Of.TryGetValue(pluginTypeId, out var builds))
        {
            Of[pluginTypeId] = builds = [];
        }

        builds.Add(new PluginBuildRef.InDirectory(path));
    }

    public IReadOnlyList<PluginBuildRef> BuildsOf(string pluginTypeId, PoolReplicaId asking) =>
        !Barred.Contains(asking) && Of.TryGetValue(pluginTypeId, out var builds) ? builds : [];

    public Task<PluginBuildRef?> InstalledAsync(string pluginTypeId, PoolReplicaId asking, CancellationToken cancellationToken) =>
        Task.FromResult(Barred.Contains(asking) ? null : Installed.GetValueOrDefault(pluginTypeId));
}
