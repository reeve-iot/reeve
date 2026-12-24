using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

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
        CallAsync(SinkTargets.Notify, new NotifyRequest(InstanceId, title, message, level, userId), PoolProtocolJson.Default.PoolEmpty, cancellationToken);

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(SinkTargets.TestNotify, new NotifyRequest(InstanceId, title, message, level, userId), PoolPluginJson.Default.TestNotifyResponse, cancellationToken).ConfigureAwait(false);
        return response.Results;
    }

    private async Task<TResponse> CallAsync<TResponse>(string target, NotifyRequest request, JsonTypeInfo<TResponse> responseInfo, CancellationToken cancellationToken)
    {
        try
        {
            return await Calls.CallAsync(InstanceId, target, request, PoolPluginJson.Default.NotifyRequest, responseInfo, PoolDeadlines.Call, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, target);
        }
    }
}
