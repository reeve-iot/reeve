using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal sealed partial class RemoteOAuthRefreshContexts(Lazy<IPluginInstanceManager> plugins, ILogger<RemoteOAuthRefreshContexts> logger)
    : IRemoteOAuthRefreshContexts
{
    public bool RunsInPool(Guid pluginInstanceId) => plugins.Value.GetPlugin(pluginInstanceId) is IPooledInstance and not PooledRemotePlugin;

    public async Task<OAuthRefreshContext?> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        if (plugins.Value.GetPlugin(pluginInstanceId) is not IPooledInstance pooled || pooled is PooledRemotePlugin)
        {
            return null;
        }

        try
        {
            var answer = await pooled.CallAsync(
                OAuthTargets.RefreshContextRead,
                new InstanceRef(pluginInstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.OAuthRefreshContextAnswer,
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The OAuth refresh context of plugin instance {InstanceId} could not be read from its pool ({Outcome}). The refresh is skipped.")]
    private static partial void LogReadFailed(ILogger logger, Guid instanceId, string outcome);
}
