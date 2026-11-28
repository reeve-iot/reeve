using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadProviderInUseException(IReadOnlyList<WorkloadSettingsBlock> blocks, string message) : Exception(message)
{
    public IReadOnlyList<WorkloadSettingsBlock> Blocks { get; } = blocks;

    public static WorkloadProviderInUseException? FromInUseBlocks(WorkloadSettingsVerdict verdict)
    {
        var blocks = verdict.Blocks.Where(block => block.Code == WorkloadSettingsBlockCodes.ProviderInUse).ToList();
        return blocks.Count == 0
            ? null
            : new WorkloadProviderInUseException(blocks, string.Join(' ', blocks.Select(block => block.Reason).Distinct()));
    }
}
