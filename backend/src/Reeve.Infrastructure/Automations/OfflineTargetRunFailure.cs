using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations;

internal static class OfflineTargetRunFailure
{
    public sealed record Reason(string Message, string? NodeId);

    public static Reason? Of(Exception exception)
    {
        string? nodeId = null;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is WorkflowNodeExecutionException node) nodeId ??= node.NodeId;
            if (current is DeviceTargetException { Code: WorkflowDeviceTargetCodes.DeviceOffline }
                or DeviceOfflineCommandException
                or SceneNotDeliveredException { EveryTargetOffline: true })
                return new Reason(current.Message, nodeId);
        }
        return null;
    }
}
