using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Examples.HelloWorldPlugin;

public sealed class HelloWorldPlugin : INotificationSink
{
    private readonly Guid instanceId;
    private readonly ILogger logger;

    public HelloWorldPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        this.logger = hostServices.Logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[HelloWorld:{InstanceId}] Plugin started", instanceId);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[HelloWorld:{InstanceId}] Plugin stopped", instanceId);
        }

        return Task.CompletedTask;
    }

    public PluginHealthReport GetHealth()
    {
        return new(
            PluginHealthStatus.Healthy,
            "Hello World plugin is ready.",
            DateTimeOffset.UtcNow);
    }

    public Task SendNotificationAsync(
        string title,
        string message,
        string? level = null,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[HelloWorld:{InstanceId}] {Title}: {Message}", instanceId, OneLine(title), OneLine(message));
        }

        Console.WriteLine($"[HelloWorld] {OneLine(title)}: {OneLine(message)}");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(
        string title,
        string message,
        string? level = null,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[HelloWorld:{InstanceId}] Test: {Title}: {Message}", instanceId, OneLine(title), OneLine(message));
        }

        Console.WriteLine($"[HelloWorld] Test: {OneLine(title)}: {OneLine(message)}");
        var result = new NotificationChannelResult("HelloWorld", true, null);
        return Task.FromResult<IReadOnlyCollection<NotificationChannelResult>>([result]);
    }

    private static string OneLine(string value) => value.Replace("\r", "\\r").Replace("\n", "\\n");

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}
