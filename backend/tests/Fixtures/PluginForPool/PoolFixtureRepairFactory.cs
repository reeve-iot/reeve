using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed class PoolFixtureRepairFactory : IPluginFactory, IRepairFlowFactory
{
    private PoolFixtureRepairPlugin? created;
    private bool silent;

    public string PluginTypeId => "pool-fixture-repair";
    public string DisplayName => "Pool fixture with repair flows of its instances";
    public string Description => "A plugin type whose repair flows depend on whether Create ran on the factory.";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReadOnlyCollection<IRepairFlow> RepairFlows =>
        silent ? [] : created is { } plugin ? [new CreatedRepairFlow(plugin)] : [new TypeRepairFlow()];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        silent = config.GetValueOrDefault("repair-flows") == "none";
        created = new PoolFixtureRepairPlugin(config.GetValueOrDefault("repair-value", "none"));
        return created;
    }
}

public sealed class PoolFixtureRepairPlugin(string value) : IOutputPlugin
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

    public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken)
    {
        if (stepId == "host-call")
        {
            await context.HostServices.TryGet<ISceneControlAccess>()!.WithSceneServiceAsync((service, token) => service.GetScenesAsync(token), cancellationToken);
            return new ConfigFlowResult.Retry("host-called");
        }

        return new ConfigFlowResult.Retry($"{plugin.Value}:{plugin.NextRead()}");
    }
}

public sealed class TypeRepairFlow : IRepairFlow
{
    public string RepairFlowId => "type-repair";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form("type-start", "type", [], "Repair from the type");

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken) =>
        Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry("type"));
}
