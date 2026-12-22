using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.Flows;

internal sealed class PluginFlows(
    PooledPluginFlows pooled,
    PluginRegistry registry) : IPluginFlows
{
    public bool IsPooled(string pluginTypeId) => PooledFactoryOf(pluginTypeId) is not null;

    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, IPluginFactory factory, Guid subjectId, CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.ConfigStartAsync(type, subjectId, cancellationToken)
            : Task.FromResult(FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoFlows));

    public Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
        IPluginFactory factory,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        Guid subjectId,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        PooledFactoryOf(context.PluginTypeId) is { } type
            ? pooled.ConfigSubmitAsync(type, stepId, answers, context, subjectId, bound, cancellationToken)
            : Task.FromResult(FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.NoFlows));

    public Task ConfigEndedAsync(
        string pluginTypeId,
        IPluginFactory factory,
        string flowId,
        ConfigFlowEndReason reason,
        CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.ConfigEndedAsync(type, flowId, reason, cancellationToken)
            : Task.CompletedTask;

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string repairFlowId, CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.RepairStartAsync(instanceId, type, repairFlowId, cancellationToken)
            : Task.FromResult(FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoFlows));

    public Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.RepairSubmitAsync(type, stepId, answers, context, bound, cancellationToken)
            : Task.FromResult(FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.NoFlows));

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId) => pooled.Actions(instanceId);

    public Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken) =>
        pooled.ActionStartAsync(instanceId, actionId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        pooled.ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        pooled.ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken);

    private PooledPluginFactory? PooledFactoryOf(string pluginTypeId) =>
        registry.Find(pluginTypeId) as PooledPluginFactory;
}
