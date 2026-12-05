using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginWithTrigger;

/// <summary>Trigger-only plugin fixture (no IPluginFactory), proving InstalledPluginFiles auto-discovers trigger registrations from installed plugin DLLs.</summary>
public sealed class TriggerFixtureRegistration : ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => [new FixtureTriggerFactory()];
}

public sealed class FixtureTriggerFactory : ITriggerPluginFactory
{
    public string TriggerTypeId => "fixture.trigger";
    public string DisplayName => "Fixture Trigger";
    public string Description => "A trigger contributed by an installed plugin DLL (test fixture).";
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new FixtureTrigger();
}

public sealed class FixtureTrigger : ITriggerPlugin
{
    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
