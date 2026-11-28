using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadSettingsBlockedException(
    WorkloadProviderId currentProvider,
    WorkloadProviderId requestedProvider,
    IReadOnlyList<WorkloadProviderSwitchBlocker> blockingInstances,
    string message) : Exception(message)
{
    public WorkloadProviderId CurrentProvider { get; } = currentProvider;

    public WorkloadProviderId RequestedProvider { get; } = requestedProvider;

    public IReadOnlyList<WorkloadProviderSwitchBlocker> BlockingInstances { get; } = blockingInstances;

    public static WorkloadSettingsBlockedException? FromSwitchBlocks(WorkloadSettingsVerdict verdict)
    {
        var blocks = verdict.Blocks.Where(block => block.Code == WorkloadSettingsBlockCodes.ProviderSwitchBlocked).ToList();
        if (blocks.Count == 0)
        {
            return null;
        }

        var instances = blocks.SelectMany(block => block.Instances).Distinct().ToList();
        var message = string.Join(' ', blocks.Select(block => block.Reason).Distinct());
        return new WorkloadSettingsBlockedException(verdict.ActiveProvider, verdict.RequestedProvider, instances, message);
    }
}
