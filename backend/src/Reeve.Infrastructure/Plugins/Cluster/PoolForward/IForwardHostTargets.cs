using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal interface IForwardHostTargets
{
    bool Handles(string target);

    Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken);
}
