using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal sealed class FlowTypeEndpoints : IPoolTypeEndpoints
{
    public void Register(IPoolHandlers handlers, PoolTypeHost types, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        types.Handle(handlers, FlowTargets.ConfigStart, empty, json.FlowStepAnswer, async (scope, _, token) =>
        {
            var factory = await ConfigFactoryAsync(scope, token).ConfigureAwait(false);
            return new FlowStepAnswer(factory.StartStep is { } step ? FlowAnswers.Step(step) : null);
        });
        types.Handle(handlers, FlowTargets.ConfigSubmit, json.ConfigSubmitRequest, json.FlowResultWire, async (scope, request, token) =>
        {
            var factory = await ConfigFactoryAsync(scope, token).ConfigureAwait(false);
            var context = new ConfigFlowContext
            {
                FlowId = request.Context.FlowId,
                UserId = request.Context.UserId,
                PluginTypeId = scope.Type.PluginTypeId,
                PriorStepAnswers = FlowAnswers.Prior(request.Context.PriorStepAnswers),
                HostServices = scope.HostServices,
                OAuth = FlowAnswers.OAuth(request.Context.OAuth),
                PendingPluginInstanceId = request.Context.PendingPluginInstanceId,
            };
            var result = await factory.SubmitAsync(request.StepId, FlowAnswers.Answers(request.Answers), context, token).ConfigureAwait(false);
            return FlowAnswers.Result(result);
        });
        types.Handle(handlers, FlowTargets.ConfigEnded, json.FlowEndedRequest, empty, async (scope, request, token) =>
        {
            var factory = await ConfigFactoryAsync(scope, token).ConfigureAwait(false);
            await factory.OnFlowEndedAsync(request.FlowId, FlowAnswers.EndReason(request.Reason), token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        types.Handle(handlers, FlowTargets.RepairStart, json.RepairStartRequest, json.FlowStepAnswer, async (scope, request, token) =>
        {
            var flow = await RepairFlowAsync(instances, scope, request.RepairFlowId, token).ConfigureAwait(false);
            return new FlowStepAnswer(FlowAnswers.Step(flow.StartStep));
        });
        types.Handle(handlers, FlowTargets.RepairSubmit, json.RepairSubmitRequest, json.FlowResultWire, async (scope, request, token) =>
        {
            if (request.Context.PluginInstanceId != scope.SubjectId)
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding subject {scope.SubjectId:N} is not the instance {request.Context.PluginInstanceId:N}");
            }

            var flow = await RepairFlowAsync(instances, scope, request.RepairFlowId, token).ConfigureAwait(false);
            var context = new RepairFlowContext
            {
                FlowId = request.Context.FlowId,
                UserId = request.Context.UserId,
                PluginInstanceId = request.Context.PluginInstanceId,
                RepairFlowId = request.RepairFlowId,
                IssueId = request.Context.IssueId,
                PriorStepAnswers = FlowAnswers.Prior(request.Context.PriorStepAnswers),
                HostServices = scope.HostServices,
            };
            var result = await flow.SubmitAsync(request.StepId, FlowAnswers.Answers(request.Answers), context, token).ConfigureAwait(false);
            return FlowAnswers.Result(result);
        });
        types.Handle(handlers, FlowTargets.ActionSubmit, json.ActionSubmitRequest, json.FlowResultWire, async (scope, request, token) =>
        {
            if (request.InstanceId != scope.SubjectId)
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding subject {scope.SubjectId:N} is not the instance {request.InstanceId:N}");
            }

            var provider = ProviderOf(instances, scope);
            var flow = ActionFlowEndpoints.Find(provider, request.ActionId)
                ?? throw new PoolCallException(PluginCallCodes.FlowUnknown, $"The binding subject {scope.SubjectId:N} has no action flow '{request.ActionId}'.");
            var own = instances.HostServicesOf(request.InstanceId)
                ?? throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding subject {scope.SubjectId:N} is not running in this pool.");
            var context = new InstanceActionContext
            {
                FlowId = request.Context.FlowId,
                UserId = request.Context.UserId,
                PluginInstanceId = request.InstanceId,
                ActionId = request.ActionId,
                PriorStepAnswers = FlowAnswers.Prior(request.Context.PriorStepAnswers),
                HostServices = new ActionStepHostServices(scope.HostServices, own),
            };
            var result = await flow.SubmitAsync(request.StepId, FlowAnswers.Answers(request.Answers), context, token).ConfigureAwait(false);
            return FlowAnswers.Result(result);
        });
    }

    private static async Task<IConfigFlowFactory> ConfigFactoryAsync(PoolTypeScope scope, CancellationToken cancellationToken) =>
        await scope.Type.FactoryAsync(cancellationToken).ConfigureAwait(false) as IConfigFlowFactory
        ?? throw new PoolCallException(PluginCallCodes.CapabilityMissing, $"The plugin type {scope.Type.PluginTypeId} has no config flow.");

    private static async Task<IRepairFlow> RepairFlowAsync(
        PoolInstanceHost instances, PoolTypeScope scope, string repairFlowId, CancellationToken cancellationToken)
    {
        var flows = instances.RepairFactoryOf(scope.SubjectId, scope.Type.PluginTypeId)?.RepairFlows;
        if (flows is null or { Count: 0 })
        {
            flows = (await scope.Type.FactoryAsync(cancellationToken).ConfigureAwait(false) as IRepairFlowFactory)?.RepairFlows;
        }

        if (flows is null or { Count: 0 })
        {
            throw new PoolCallException(PluginCallCodes.CapabilityMissing, $"The plugin type {scope.Type.PluginTypeId} publishes no repair flows.");
        }

        return flows.FirstOrDefault(flow => string.Equals(flow.RepairFlowId, repairFlowId, StringComparison.Ordinal))
            ?? throw new PoolCallException(PluginCallCodes.FlowUnknown, $"The plugin type {scope.Type.PluginTypeId} publishes no repair flow '{repairFlowId}'.");
    }

    private static IInstanceActionFlowProvider ProviderOf(PoolInstanceHost instances, PoolTypeScope scope)
    {
        try
        {
            return instances.ContractOf<IInstanceActionFlowProvider>(scope.SubjectId);
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding subject {scope.SubjectId:N} is not running in this pool.");
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.CapabilityMissing)
        {
            throw new PoolCallException(PluginCallCodes.CapabilityMissing, $"The binding subject {scope.SubjectId:N} has no action flows.");
        }
    }
}
