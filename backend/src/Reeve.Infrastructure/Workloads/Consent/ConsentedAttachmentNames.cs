using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain.Network;

namespace Reeve.Infrastructure.Workloads.Consent;

public static class ConsentedAttachmentNames
{
    public static IReadOnlyList<string>? Of(
        WorkloadManifest manifest,
        WorkloadPrivilegeRequirements requirements,
        IReadOnlyDictionary<string, string?> resolvedParameters)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        return requirements.NetworkMode == WorkloadNetworkMode.OperatorNetwork
            ? Applied(manifest, resolvedParameters)
            : null;
    }

    public static IReadOnlyList<string> Applied(
        WorkloadManifest manifest, IReadOnlyDictionary<string, string?> resolvedParameters)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(resolvedParameters);
        return WorkloadNetworkAttachments.Resolve(
            manifest,
            resolvedParameters
                .Where(entry => entry.Value is not null)
                .ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal));
    }
}
