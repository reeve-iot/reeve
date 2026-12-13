using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal interface IPoolTypeOperation
{
    string Name { get; }

    Task<JsonElement> RunAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken);
}
