using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Domain.Workloads;

public sealed record ConsentedDeploymentProfile
{
    public IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> Workloads { get; init; }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> AttachmentNames { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    public ConsentedDeploymentProfile(IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> workloads)
    {
        Workloads = workloads ?? throw new ArgumentNullException(nameof(workloads));
    }
}
