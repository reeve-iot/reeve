using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

internal sealed class CrossReplicaStubFactory(string pluginTypeId) : IPluginFactory
{
    public string PluginTypeId { get; } = pluginTypeId;

    public string DisplayName => "Cross-replica stub";

    public string Description => "An in-process input plugin that starts and stays running.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.DevicesRead];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("greeting", "Greeting", PluginConfigFieldType.Text, false, false, null, null),
    ];

    public static void RegisterOn(IServiceProvider host, string pluginTypeId) =>
        host.GetRequiredService<PluginRegistry>()
            .TryRegister(new CrossReplicaStubFactory(pluginTypeId), PluginFactoryOrigin.HotNativeInstall, null);

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new Copy();

    private sealed class Copy : IInputPlugin
    {
        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, "Cross-replica stub.", DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
