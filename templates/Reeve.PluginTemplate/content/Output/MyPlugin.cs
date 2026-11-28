using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Acme.MyPlugin;

public sealed class MyPlugin : IOutputPlugin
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

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
