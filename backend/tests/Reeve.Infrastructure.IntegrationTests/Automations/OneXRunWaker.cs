using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

internal sealed class OneXRunWaker(ReeveWorkflowWakeSource source) : IWorkflowRunWaker
{
    public static readonly WorkflowSuspensionKind[] Kinds =
    [
        WorkflowSuspensionKind.WaitForTrigger,
        WorkflowSuspensionKind.WaitTemplate,
        WorkflowSuspensionKind.Sleep,
        WorkflowSuspensionKind.SubWorkflow,
        WorkflowSuspensionKind.Predicate,
    ];

    public Task<IReadOnlyList<Guid>> FireAsync(
        Guid triggerId,
        Func<IReadOnlyDictionary<string, object?>?> payload,
        Func<CancellationToken, Task<bool>> shouldWake,
        CancellationToken cancellationToken) =>
        source.WakeAndNameRunsWaitingForAsync(triggerId.ToString(), payload, shouldWake, cancellationToken);

    public Task<int> ReportAsync(
        Guid deviceId,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        IWorkflowOwnerDeviceView ownerDeviceView,
        CancellationToken cancellationToken) =>
        source.WakeRunsWaitingOnPropertiesAsync(deviceId, state, ownerDeviceView, cancellationToken);
}
