using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins;

internal interface IPluginInstanceRefusals
{
    Task SettleAsync(IReadOnlyDictionary<Guid, PluginInstanceRowState> rows, CancellationToken cancellationToken);
}
