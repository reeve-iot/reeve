using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Tests.Shared;

internal sealed class DirectPluginFlows(PluginRegistry pluginRegistry, IPluginInstanceManager pluginInstanceManager) : IPluginFlows
{
    public bool IsPooled(string pluginTypeId) => false;

    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, IPluginFactory factory, Guid subjectId, CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<IConfigFlowFactory>(factory) is not { } flowFactory)
        {
            return Task.FromResult(FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoFlows));
        }

        return Task.FromResult(flowFactory.StartStep is { } startStep
            ? FlowAnswer<ConfigFlowStep>.Found(startStep)
            : FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoStartStep));
    }

    public async Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
        IPluginFactory factory,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        Guid subjectId,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<IConfigFlowFactory>(factory) is not { } flowFactory)
        {
            return FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.NoFlows);
        }

        return FlowAnswer<ConfigFlowResult>.Found(
            await flowFactory.SubmitAsync(stepId, answers, context, cancellationToken).ConfigureAwait(false));
    }

    public async Task ConfigEndedAsync(
        string pluginTypeId, IPluginFactory factory, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<IConfigFlowFactory>(factory) is { } flowFactory)
        {
            await flowFactory.OnFlowEndedAsync(flowId, reason, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string repairFlowId, CancellationToken cancellationToken)
    {
        var flows = ResolveRepairFlows(instanceId, pluginTypeId);
        if (flows.Count == 0)
        {
            return Task.FromResult(FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoFlows));
        }

        return Task.FromResult(FindRepairFlow(flows, repairFlowId) is { } flow
            ? FlowAnswer<ConfigFlowStep>.Found(flow.StartStep)
            : FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.UnknownFlow));
    }

    public async Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        var flows = ResolveRepairFlows(context.PluginInstanceId, pluginTypeId);
        if (flows.Count == 0)
        {
            return FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.NoFlows);
        }

        if (FindRepairFlow(flows, context.RepairFlowId) is not { } flow)
        {
            return FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.UnknownFlow);
        }

        return FlowAnswer<ConfigFlowResult>.Found(
            await flow.SubmitAsync(stepId, answers, context, cancellationToken).ConfigureAwait(false));
    }

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId)
    {
        if (PluginCapabilities.Of<IInstanceActionFlowProvider>(pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId)) is not { } provider)
        {
            return [];
        }

        return provider.InstanceActionFlows
            .Select(f => new ActionEntry(f.ActionId, f.Label, f.RequiredClientCapability))
            .ToArray();
    }

    public Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken)
    {
        var found = ResolveActionFlow(instanceId, actionId);
        return Task.FromResult(found.Flow is { } flow
            ? FlowAnswer<ConfigFlowStep>.Found(flow.StartStep)
            : FlowAnswer<ConfigFlowStep>.Missing(found.Lookup));
    }

    public async Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        var found = ResolveActionFlow(context.PluginInstanceId, context.ActionId);
        if (found.Flow is not { } flow)
        {
            return FlowAnswer<ConfigFlowResult>.Missing(found.Lookup);
        }

        return FlowAnswer<ConfigFlowResult>.Found(
            await flow.SubmitAsync(stepId, answers, context, cancellationToken).ConfigureAwait(false));
    }

    public async Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<IInstanceActionFlowProvider>(pluginInstanceManager.GetPlugin(instanceId)) is { } provider
            && FindActionFlow(provider, actionId) is { } flow)
        {
            await flow.OnFlowEndedAsync(flowId, reason, cancellationToken).ConfigureAwait(false);
        }
    }

    private IReadOnlyCollection<IRepairFlow> ResolveRepairFlows(Guid instanceId, string pluginTypeId)
    {
        var instanceFactory = PluginCapabilities.Of<IRepairFlowFactory>(pluginInstanceManager.GetPlugin(instanceId));
        if (instanceFactory is not null)
        {
            var flows = instanceFactory.RepairFlows;
            if (flows.Count > 0)
            {
                return flows;
            }
        }

        return PluginCapabilities.Of<IRepairFlowFactory>(pluginRegistry.Find(pluginTypeId)) is { } factory ? factory.RepairFlows : [];
    }

    private static IRepairFlow? FindRepairFlow(IReadOnlyCollection<IRepairFlow> flows, string repairFlowId) =>
        flows.FirstOrDefault(f => string.Equals(f.RepairFlowId, repairFlowId, StringComparison.Ordinal));

    private (FlowLookup Lookup, IInstanceActionFlow? Flow) ResolveActionFlow(Guid instanceId, string actionId)
    {
        if (pluginInstanceManager.GetPlugin(instanceId) is not { } plugin)
        {
            return (FlowLookup.NotRunning, null);
        }

        if (PluginCapabilities.Of<IInstanceActionFlowProvider>(plugin) is not { } provider)
        {
            return (FlowLookup.NoFlows, null);
        }

        return FindActionFlow(provider, actionId) is { } flow
            ? (FlowLookup.Found, flow)
            : (FlowLookup.UnknownFlow, null);
    }

    private static IInstanceActionFlow? FindActionFlow(IInstanceActionFlowProvider provider, string actionId) =>
        provider.InstanceActionFlows.FirstOrDefault(f => string.Equals(f.ActionId, actionId, StringComparison.Ordinal));
}
