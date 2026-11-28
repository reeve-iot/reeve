using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.PreflightFixture;

/// <summary>A minimal, well-formed IPluginFactory. PluginTypeId returns a literal string so the
/// IL-inspection heuristic in PluginPreflightValidator can recover it.</summary>
public sealed class ValidInputFactory : IPluginFactory
{
    public string PluginTypeId => "preflight-fixture-input";
    public string DisplayName => "Preflight Fixture (Input)";
    public string Description => "Fixture for the preflight validator unit tests.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new ValidInputPlugin();
}


internal sealed class ValidInputPlugin : IReevePlugin, IInputPlugin
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
}
