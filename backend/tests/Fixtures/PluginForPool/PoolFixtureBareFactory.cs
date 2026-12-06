using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class PoolFixtureBareFactory : IPluginFactory
{
    public string PluginTypeId => "pool-fixture-bare";
    public string DisplayName => "Pool fixture without contracts";
    public string Description => "A plugin that implements no optional contract.";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PoolFixtureBarePlugin();
}

public sealed class PoolFixtureBarePlugin : IReevePlugin
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
