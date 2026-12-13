using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal interface IForwardHostTargets
{
    IReadOnlyCollection<string> Targets { get; }

    Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken);
}
