using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.Flows;

internal sealed class PluginFlows(
    InProcessPluginFlows inProcess,
    PooledPluginFlows pooled,
    PluginRegistry registry,
    IPluginInstanceManager instances) : IPluginFlows
{
    public bool IsPooled(string pluginTypeId) => PooledFactoryOf(pluginTypeId) is not null;

    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, IPluginFactory factory, Guid subjectId, CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.ConfigStartAsync(type, subjectId, cancellationToken)
            : inProcess.ConfigStartAsync(pluginTypeId, factory, subjectId, cancellationToken);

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
            : inProcess.ConfigSubmitAsync(factory, stepId, answers, context, subjectId, bound, cancellationToken);

    public Task ConfigEndedAsync(
        string pluginTypeId,
        IPluginFactory factory,
        string flowId,
        ConfigFlowEndReason reason,
        CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.ConfigEndedAsync(type, flowId, reason, cancellationToken)
            : inProcess.ConfigEndedAsync(pluginTypeId, factory, flowId, reason, cancellationToken);

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string repairFlowId, CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.RepairStartAsync(instanceId, type, repairFlowId, cancellationToken)
            : inProcess.RepairStartAsync(instanceId, pluginTypeId, repairFlowId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        PooledFactoryOf(pluginTypeId) is { } type
            ? pooled.RepairSubmitAsync(type, stepId, answers, context, bound, cancellationToken)
            : inProcess.RepairSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId) =>
        instances.GetLoadedOrRemotePlugin(instanceId) switch
        {
            PooledInstance => pooled.Actions(instanceId),
            _ => inProcess.Actions(instanceId),
        };

    public Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken) =>
        instances.GetPlugin(instanceId) is PooledInstance
            ? pooled.ActionStartAsync(instanceId, actionId, cancellationToken)
            : inProcess.ActionStartAsync(instanceId, actionId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        instances.GetPlugin(context.PluginInstanceId) is PooledInstance
            ? pooled.ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken)
            : inProcess.ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        instances.GetPlugin(instanceId) is PooledInstance
            ? pooled.ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken)
            : inProcess.ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken);

    private PooledPluginFactory? PooledFactoryOf(string pluginTypeId) =>
        registry.Find(pluginTypeId) as PooledPluginFactory;
}
