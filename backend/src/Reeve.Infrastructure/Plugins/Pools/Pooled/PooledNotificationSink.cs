using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledNotificationSink(IPooledInstance owner) : PooledPluginProxy(owner), INotificationSink
{
    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        Owner.CallAsync(
            SinkTargets.Notify,
            new NotifyRequest(Owner.InstanceId, title, message, level, userId),
            PoolPluginJson.Default.NotifyRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken);

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var response = await Owner.CallAsync(
            SinkTargets.TestNotify,
            new NotifyRequest(Owner.InstanceId, title, message, level, userId),
            PoolPluginJson.Default.NotifyRequest,
            PoolPluginJson.Default.TestNotifyResponse,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
        return response.Results
            .Select(result => result with
            {
                ChannelName = PoolCallLimits.CutMessage(result.ChannelName),
                ErrorMessage = PoolCallLimits.CutMessage(result.ErrorMessage),
            })
            .ToList();
    }
}
