using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.Flows;

internal sealed class PluginFlows(
    InProcessPluginFlows inProcess,
    PooledPluginFlows pooled,
    IPooledPluginTypes types,
    IPluginAssemblyPaths assemblyPaths,
    IPluginInstanceManager instances) : IPluginFlows
{
    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, IPluginFactory factory, Guid subjectId, CancellationToken cancellationToken) =>
        PoolPathOf(pluginTypeId) is { } path
            ? pooled.ConfigStartAsync(pluginTypeId, path, subjectId, cancellationToken)
            : inProcess.ConfigStartAsync(pluginTypeId, factory, subjectId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
        IPluginFactory factory,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        Guid subjectId,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        PoolPathOf(context.PluginTypeId) is { } path
            ? pooled.ConfigSubmitAsync(context.PluginTypeId, path, stepId, answers, context, subjectId, bound, cancellationToken)
            : inProcess.ConfigSubmitAsync(factory, stepId, answers, context, subjectId, bound, cancellationToken);

    public Task ConfigEndedAsync(
        string pluginTypeId,
        IPluginFactory factory,
        string flowId,
        ConfigFlowEndReason reason,
        CancellationToken cancellationToken) =>
        PoolPathOf(pluginTypeId) is { } path
            ? pooled.ConfigEndedAsync(pluginTypeId, path, flowId, reason, cancellationToken)
            : inProcess.ConfigEndedAsync(pluginTypeId, factory, flowId, reason, cancellationToken);

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string repairFlowId, CancellationToken cancellationToken) =>
        PoolPathOf(pluginTypeId) is { } path
            ? pooled.RepairStartAsync(instanceId, pluginTypeId, path, repairFlowId, cancellationToken)
            : inProcess.RepairStartAsync(instanceId, pluginTypeId, repairFlowId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        PoolPathOf(pluginTypeId) is { } path
            ? pooled.RepairSubmitAsync(pluginTypeId, path, stepId, answers, context, bound, cancellationToken)
            : inProcess.RepairSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId) =>
        instances.GetLoadedPlugin(instanceId) is PooledPlugin ? pooled.Actions(instanceId) : inProcess.Actions(instanceId);

    public Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken) =>
        instances.GetPlugin(instanceId) is PooledPlugin
            ? pooled.ActionStartAsync(instanceId, actionId, cancellationToken)
            : inProcess.ActionStartAsync(instanceId, actionId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        TimeSpan bound,
        CancellationToken cancellationToken) =>
        instances.GetPlugin(context.PluginInstanceId) is PooledPlugin
            ? pooled.ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken)
            : inProcess.ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        instances.GetPlugin(instanceId) is PooledPlugin
            ? pooled.ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken)
            : inProcess.ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken);

    private string? PoolPathOf(string pluginTypeId) =>
        types.RunsInPool(pluginTypeId) && assemblyPaths.Resolve(pluginTypeId) is PluginAssemblyPathSelection.Resolved resolved
            ? resolved.Path
            : null;
}
