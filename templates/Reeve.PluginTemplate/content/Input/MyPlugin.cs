using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Acme.MyPlugin;

public sealed class MyPlugin : IInputPlugin
{
    private readonly Guid instanceId;
    private readonly ILogger logger;
    private readonly IReadOnlyDictionary<string, string> config;

    public MyPlugin(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        this.config = config;
        this.logger = hostServices.Logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("[MyPlugin:{InstanceId}] Starting", instanceId);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("[MyPlugin:{InstanceId}] Stopping", instanceId);
        return Task.CompletedTask;
    }

    public PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Healthy, "Plugin is ready.", DateTimeOffset.UtcNow);

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("[MyPlugin:{InstanceId}] Resyncing devices", instanceId);
        return Task.CompletedTask;
    }

    public Task SendDeviceCommandAsync(
        string deviceSourceId,
        string commandName,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "[MyPlugin:{InstanceId}] Command {Command} on {Device}: {Payload}",
            instanceId, commandName, deviceSourceId, payloadJson);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
