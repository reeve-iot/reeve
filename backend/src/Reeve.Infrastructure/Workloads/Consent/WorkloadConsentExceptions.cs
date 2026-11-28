namespace Reeve.Infrastructure.Workloads.Consent;

public sealed class WorkloadConsentHoldFailedException(IReadOnlyList<string> moduleIds)
    : InvalidOperationException(
        $"Workload consent could neither be enforced nor its workloads held for: {string.Join(", ", moduleIds)}.")
{
    public IReadOnlyList<string> ModuleIds { get; } = moduleIds;
}
