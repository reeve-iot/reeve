using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal interface IPoolForward
{
    Task<JsonElement> ForwardAsync(
        PoolForwardDestination destination, string target, JsonElement body, TimeSpan deadline, CancellationToken cancellationToken);
}
