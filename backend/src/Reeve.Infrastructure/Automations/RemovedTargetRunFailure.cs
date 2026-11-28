using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations;

internal static class RemovedTargetRunFailure
{
    public sealed record Reason(string Message, string? NodeId);

    public static Reason? Of(Exception exception)
    {
        string? nodeId = null;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is WorkflowNodeExecutionException node) nodeId ??= node.NodeId;
            if (current is DeviceTargetException { Code: WorkflowDeviceTargetCodes.DeviceNotFound }
                or Reeve.Application.Devices.DeviceNotFoundException
                or HelperNotFoundDomainException
                or SceneNotDeliveredException { EveryTargetRemoved: true })
                return new Reason(current.Message, nodeId);
        }
        return null;
    }
}
