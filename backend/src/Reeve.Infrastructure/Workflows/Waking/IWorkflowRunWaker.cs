using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Workflows.Waking;

internal interface IWorkflowRunWaker
{
    Task<IReadOnlyList<Guid>> FireAsync(
        Guid triggerId,
        Func<IReadOnlyDictionary<string, object?>?> payload,
        Func<CancellationToken, Task<bool>> shouldWake,
        CancellationToken cancellationToken);

    Task<int> ReportAsync(
        Guid deviceId,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        IReadOnlyList<WaitingRun> waitingRuns,
        IWorkflowOwnerDeviceView ownerDeviceView,
        CancellationToken cancellationToken);
}
