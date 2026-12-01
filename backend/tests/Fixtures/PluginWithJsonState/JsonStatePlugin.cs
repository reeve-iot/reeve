using System.Text.Json;
using Reeve.PluginAbstractions;

namespace PluginWithJsonState;

public sealed record StoredState(string Name, int Count, IReadOnlyList<string> Tags);

public sealed class JsonStateRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new JsonStateFactory()];
}

/// <summary>Round-trips its own record through System.Text.Json's reflection path, which is how a plugin that
/// persists its state leaves its types in the framework's static member-accessor cache.</summary>
public sealed class JsonStateFactory : IPluginFactory
{
    public string PluginTypeId => "lazy-dependency";
    public string DisplayName => "Json State";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices) =>
        new JsonStatePlugin();
}

public sealed class JsonStatePlugin : IReevePlugin
{
    private StoredState? _state;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new StoredState("a", 1, ["x", "y"]));
        _state = JsonSerializer.Deserialize<StoredState>(json);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => throw new NotSupportedException("Fixture only.");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
