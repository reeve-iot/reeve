using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

internal sealed class HostedPluginFlows(
    PluginRegistry registry, PluginFlows pooled, DirectPluginFlows direct, AddedRemotePlugins added) : IPluginFlows
{
    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, IPluginFactory factory, Guid subjectId, CancellationToken cancellationToken) =>
        OfType(pluginTypeId).ConfigStartAsync(pluginTypeId, factory, subjectId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
        IPluginFactory factory, string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context,
        Guid subjectId, TimeSpan bound, CancellationToken cancellationToken) =>
        OfType(context.PluginTypeId).ConfigSubmitAsync(factory, stepId, answers, context, subjectId, bound, cancellationToken);

    public Task ConfigEndedAsync(
        string pluginTypeId, IPluginFactory factory, string flowId, Guid subjectId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        OfType(pluginTypeId).ConfigEndedAsync(pluginTypeId, factory, flowId, subjectId, reason, cancellationToken);

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string repairFlowId, CancellationToken cancellationToken) =>
        OfType(pluginTypeId).RepairStartAsync(instanceId, pluginTypeId, repairFlowId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId, string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context,
        TimeSpan bound, CancellationToken cancellationToken) =>
        OfType(pluginTypeId).RepairSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId) => OfInstance(instanceId).Actions(instanceId);

    public Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken) =>
        OfInstance(instanceId).ActionStartAsync(instanceId, actionId, cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId, string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context,
        TimeSpan bound, CancellationToken cancellationToken) =>
        OfInstance(context.PluginInstanceId).ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken);

    public Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        OfInstance(instanceId).ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken);

    private IPluginFlows OfType(string pluginTypeId) => registry.Find(pluginTypeId) is PooledPluginFactory ? pooled : direct;

    private IPluginFlows OfInstance(Guid instanceId) => added.FindAdded(instanceId) is null ? pooled : direct;
}
