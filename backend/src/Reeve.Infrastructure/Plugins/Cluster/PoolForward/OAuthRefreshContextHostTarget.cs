using System.Text.Json;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class OAuthRefreshContextHostTarget : IForwardHostTargets
{
    public IReadOnlyCollection<string> Targets { get; } = [PoolForwardTargets.OAuthRefreshContextRead];

    public Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken)
    {
        var answer = PluginOAuthRefreshContexts.TryGet(request.InstanceId, out var context)
            ? new OAuthRefreshContextAnswer(context)
            : new OAuthRefreshContextAnswer(null);
        return Task.FromResult(JsonSerializer.SerializeToElement(answer, PoolForwardJsonContext.Default.OAuthRefreshContextAnswer));
    }
}
