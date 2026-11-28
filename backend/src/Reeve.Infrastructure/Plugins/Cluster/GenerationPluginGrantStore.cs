using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class GenerationPluginGrantStore(PluginGrantState state) : IPluginGrantStore
{
    public Task<StoredGrant?> LoadAsync(Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
        Task.FromResult(state.Lookup(repositoryId, pluginTypeId));
}
