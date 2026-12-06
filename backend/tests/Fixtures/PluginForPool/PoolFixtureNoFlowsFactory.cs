using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed class PoolFixtureNoFlowsFactory : IPluginFactory, IConfigFlowFactory, IRepairFlowFactory
{
    public string PluginTypeId => "pool-fixture-no-flows";
    public string DisplayName => "Pool fixture without flows";
    public string Description => "A plugin type whose flow contracts publish nothing.";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public ConfigFlowStep? StartStep => null;

    public IReadOnlyCollection<IRepairFlow> RepairFlows => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PoolFixtureBarePlugin();

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
        throw new NotSupportedException("The fixture has no config flow.");
}
