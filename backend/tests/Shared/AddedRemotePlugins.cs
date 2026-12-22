using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;

namespace Reeve.Tests.Shared;

internal sealed class AddedRemotePlugins(IRemotePlugins real) : IRemotePlugins
{
    public const string PoolId = "added-by-the-test";

    private readonly ConcurrentDictionary<Guid, RemotePlugin> added = new();

    public AddedRemotePlugins()
        : this(NoRemotePlugins.Instance)
    {
    }

    public Guid Add(string pluginTypeId, IReevePlugin plugin)
    {
        var instanceId = Guid.NewGuid();
        Add(instanceId, pluginTypeId, plugin);
        return instanceId;
    }

    public void Add(Guid instanceId, string pluginTypeId, IReevePlugin plugin) =>
        added[instanceId] = new RemotePlugin(instanceId, pluginTypeId, PoolId, plugin is IHttpEndpointPlugin, plugin);

    public void Remove(Guid instanceId) => added.TryRemove(instanceId, out _);

    public RemotePlugin? FindAdded(Guid instanceId) => added.GetValueOrDefault(instanceId);

    public IReadOnlyCollection<RemotePlugin> Added => [.. added.Values];

    public RemotePlugin? Find(Guid instanceId) => FindAdded(instanceId) ?? real.Find(instanceId);

    public IReadOnlyList<RemotePlugin> All() => [.. real.All(), .. added.Values];
}
