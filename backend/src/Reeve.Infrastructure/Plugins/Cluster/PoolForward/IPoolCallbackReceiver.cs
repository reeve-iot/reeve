using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal interface IPoolCallbackReceiver
{
    Task<string?> ReceiveAsync(JsonElement body, CancellationToken cancellationToken);

    Task EndAsync(CancellationToken cancellationToken);
}
