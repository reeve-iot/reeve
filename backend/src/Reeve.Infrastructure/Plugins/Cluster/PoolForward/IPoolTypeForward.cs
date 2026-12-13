using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal interface IPoolTypeForward
{
    Task<JsonElement> ForwardAsync(
        PoolTypeForwardDestination destination,
        string operation,
        JsonElement body,
        TimeSpan deadline,
        Guid? callId,
        CancellationToken cancellationToken);
}
