using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed class PoolFixtureRepairFactory : IPluginFactory, IRepairFlowFactory
{
    private PoolFixtureRepairPlugin? created;

    public string PluginTypeId => "pool-fixture-repair";
    public string DisplayName => "Pool fixture with repair flows of its instances";
    public string Description => "A plugin type whose repair flows exist only after Create ran on the factory.";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReadOnlyCollection<IRepairFlow> RepairFlows => created is { } plugin ? [new CreatedRepairFlow(plugin)] : [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        created = new PoolFixtureRepairPlugin(config.GetValueOrDefault("repair-value", "none"));
        return created;
    }
}

public sealed class PoolFixtureRepairPlugin(string value) : IReevePlugin, IOutputPlugin
{
    private int reads;

    public string Value => value;

    public int NextRead() => Interlocked.Increment(ref reads);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class CreatedRepairFlow(PoolFixtureRepairPlugin plugin) : IRepairFlow
{
    public string RepairFlowId => "created-repair";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form("created-start", plugin.Value, [], "Repair from the created plugin");

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken) =>
        Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry($"{plugin.Value}:{plugin.NextRead()}"));
}
