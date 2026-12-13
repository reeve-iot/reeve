using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal sealed partial class RemoteOAuthRefreshContexts(Lazy<IPluginInstanceManager> plugins, ILogger<RemoteOAuthRefreshContexts> logger)
    : IRemoteOAuthRefreshContexts
{
    public async Task<OAuthRefreshContext?> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        if (plugins.Value.GetPlugin(pluginInstanceId) is not PooledRemotePlugin remote)
        {
            return null;
        }

        try
        {
            var answer = await remote.CallAsync(
                PoolForwardTargets.OAuthRefreshContextRead,
                new InstanceRef(pluginInstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolForwardJsonContext.Default.OAuthRefreshContextAnswer,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
            return answer.Context;
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            LogReadFailed(logger, pluginInstanceId, exception is PooledPluginCallException call ? call.Code : exception.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The OAuth refresh context of plugin instance {InstanceId} could not be read from the replica that hosts its pool ({Outcome}). The refresh is skipped.")]
    private static partial void LogReadFailed(ILogger logger, Guid instanceId, string outcome);
}
