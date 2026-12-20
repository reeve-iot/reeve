using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Instances;

internal sealed class FlowStepEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            FlowTargets.InstanceActionSubmit,
            json.InstanceActionSubmitRequest,
            json.FlowResultWire,
            async (request, _, cancellationToken) =>
            {
                var submit = request.Submit;
                RequireNamed(request.InstanceId, submit.InstanceId);
                var provider = ProviderOf(instances, request.InstanceId);
                RequireGrantOf(instances, request.InstanceId, request.Scope);
                var flow = ActionFlowEndpoints.Find(provider, submit.ActionId)
                    ?? throw new PoolCallException(PluginCallCodes.FlowUnknown, $"The instance {request.InstanceId:N} has no action flow '{submit.ActionId}'.");
                var own = instances.HostServicesOf(request.InstanceId)
                    ?? throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {request.InstanceId:N} is not running in this pool.");
                await using var step = instances.OpenStepServices(request.InstanceId, request.Scope);
                var context = new InstanceActionContext
                {
                    FlowId = submit.Context.FlowId,
                    UserId = submit.Context.UserId,
                    PluginInstanceId = request.InstanceId,
                    ActionId = submit.ActionId,
                    PriorStepAnswers = FlowAnswers.Prior(submit.Context.PriorStepAnswers),
                    HostServices = new ActionStepHostServices(step.Services, own),
                };
                var result = await instances.InvokePluginAsync(
                    request.InstanceId,
                    token => flow.SubmitAsync(submit.StepId, FlowAnswers.Answers(submit.Answers), context, token),
                    cancellationToken).ConfigureAwait(false);
                return FlowAnswers.Result(result);
            });
        handlers.Handle(
            FlowTargets.InstanceRepairStart,
            json.InstanceRepairStartRequest,
            json.InstanceRepairStartAnswer,
            (request, _, _) =>
            {
                var answer = RepairFlowOf(instances, request.InstanceId, request.PluginTypeId, request.Start.RepairFlowId) is { } flow
                    ? new FlowStepAnswer(FlowAnswers.Step(flow.StartStep))
                    : null;
                return Task.FromResult(new InstanceRepairStartAnswer(answer));
            });
        handlers.Handle(
            FlowTargets.InstanceRepairSubmit,
            json.InstanceRepairSubmitRequest,
            json.InstanceRepairSubmitAnswer,
            async (request, _, cancellationToken) =>
            {
                var submit = request.Submit;
                RequireNamed(request.InstanceId, submit.Context.PluginInstanceId);
                if (RepairFlowOf(instances, request.InstanceId, request.PluginTypeId, submit.RepairFlowId) is not { } flow)
                {
                    return new InstanceRepairSubmitAnswer(null);
                }

                RequireGrantOf(instances, request.InstanceId, request.Scope);
                await using var step = instances.OpenStepServices(request.InstanceId, request.Scope);
                var context = new RepairFlowContext
                {
                    FlowId = submit.Context.FlowId,
                    UserId = submit.Context.UserId,
                    PluginInstanceId = submit.Context.PluginInstanceId,
                    RepairFlowId = submit.RepairFlowId,
                    IssueId = submit.Context.IssueId,
                    PriorStepAnswers = FlowAnswers.Prior(submit.Context.PriorStepAnswers),
                    HostServices = step.Services,
                };
                var result = await instances.InvokePluginAsync(
                    request.InstanceId,
                    token => flow.SubmitAsync(submit.StepId, FlowAnswers.Answers(submit.Answers), context, token),
                    cancellationToken).ConfigureAwait(false);
                return new InstanceRepairSubmitAnswer(FlowAnswers.Result(result));
            });
    }

    private static void RequireNamed(Guid instanceId, Guid named)
    {
        if (named != instanceId)
        {
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} was sent a step of the instance {named:N}.");
        }
    }

    private static void RequireGrantOf(PoolInstanceHost instances, Guid instanceId, StepScope scope)
    {
        if (instances.PluginTypeIdOf(instanceId) is not { } pluginTypeId)
        {
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");
        }

        if (!string.Equals(pluginTypeId, scope.Grant.PluginTypeId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is of the plugin type {pluginTypeId}, not {scope.Grant.PluginTypeId}.");
        }
    }

    private static IRepairFlow? RepairFlowOf(PoolInstanceHost instances, Guid instanceId, string pluginTypeId, string repairFlowId)
    {
        var flows = instances.RepairFactoryOf(instanceId, pluginTypeId)?.RepairFlows;
        if (flows is null or { Count: 0 })
        {
            return null;
        }

        return flows.FirstOrDefault(flow => string.Equals(flow.RepairFlowId, repairFlowId, StringComparison.Ordinal))
            ?? throw new PoolCallException(PluginCallCodes.FlowUnknown, $"The plugin type {pluginTypeId} publishes no repair flow '{repairFlowId}'.");
    }

    private static IInstanceActionFlowProvider ProviderOf(PoolInstanceHost instances, Guid instanceId)
    {
        try
        {
            return instances.ContractOf<IInstanceActionFlowProvider>(instanceId);
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.CapabilityMissing)
        {
            throw new PoolCallException(PluginCallCodes.CapabilityMissing, $"The instance {instanceId:N} has no action flows.");
        }
    }
}
