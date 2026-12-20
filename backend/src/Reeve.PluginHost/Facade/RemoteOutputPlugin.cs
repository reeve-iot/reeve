using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal class RemoteOutputPlugin(Guid instanceId, IInstanceCalls calls, PluginHealthReport health) : IOutputPlugin
{
    protected Guid InstanceId { get; } = instanceId;

    protected IInstanceCalls Calls { get; } = calls;

    public Task StartAsync(CancellationToken cancellationToken) => throw OwnedByThePool();

    public Task StopAsync(CancellationToken cancellationToken) => throw OwnedByThePool();

    public PluginHealthReport GetHealth() => health;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static InvalidOperationException OwnedByThePool() =>
        new("An instance that runs on another silo of the pool is started and stopped by the pool, not by a plugin part.");
}

internal sealed class RemoteNotificationSink(Guid instanceId, IInstanceCalls calls, PluginHealthReport health)
    : RemoteOutputPlugin(instanceId, calls, health), INotificationSink
{
    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        Calls.CallAsync(
            InstanceId,
            SinkTargets.Notify,
            new NotifyRequest(InstanceId, title, message, level, userId),
            PoolPluginJson.Default.NotifyRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken);

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var response = await Calls.CallAsync(
            InstanceId,
            SinkTargets.TestNotify,
            new NotifyRequest(InstanceId, title, message, level, userId),
            PoolPluginJson.Default.NotifyRequest,
            PoolPluginJson.Default.TestNotifyResponse,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
        return response.Results;
    }
}
