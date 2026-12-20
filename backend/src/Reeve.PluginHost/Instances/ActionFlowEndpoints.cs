using Reeve.PluginAbstractions.Actions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Instances;

internal sealed class ActionFlowEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            FlowTargets.ActionStart,
            json.ActionStartRequest,
            json.FlowStepAnswer,
            async (request, _, cancellationToken) =>
            {
                var provider = instances.ContractOf<IInstanceActionFlowProvider>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    _ => Task.FromResult(
                        Find(provider, request.ActionId) is { } flow
                            ? new FlowStepAnswer(FlowAnswers.Step(flow.StartStep))
                            : throw new PoolCallException(PluginCallCodes.FlowUnknown, $"The instance {request.InstanceId:N} has no action flow '{request.ActionId}'.")),
                    cancellationToken).ConfigureAwait(false);
            });
        handlers.Handle(
            FlowTargets.ActionEnded,
            json.ActionEndedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (request, _, cancellationToken) =>
            {
                IInstanceActionFlowProvider provider;
                try
                {
                    provider = instances.ContractOf<IInstanceActionFlowProvider>(request.InstanceId);
                }
                catch (PoolCallException exception) when (exception.Code == PluginCallCodes.CapabilityMissing)
                {
                    return new PoolEmpty();
                }

                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        if (Find(provider, request.ActionId) is { } flow)
                        {
                            await flow.OnFlowEndedAsync(request.FlowId, FlowAnswers.EndReason(request.Reason), token).ConfigureAwait(false);
                        }

                        return new PoolEmpty();
                    },
                    cancellationToken).ConfigureAwait(false);
            });
    }

    internal static IInstanceActionFlow? Find(IInstanceActionFlowProvider provider, string actionId) =>
        provider.InstanceActionFlows.FirstOrDefault(flow => string.Equals(flow.ActionId, actionId, StringComparison.Ordinal));
}
