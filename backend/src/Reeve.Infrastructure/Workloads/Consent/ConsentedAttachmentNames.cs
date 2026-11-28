using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain.Network;

namespace Reeve.Infrastructure.Workloads.Consent;

public static class ConsentedAttachmentNames
{
    public static IReadOnlyList<string>? Of(
        WorkloadPrivilegeRequirements requirements, IReadOnlyDictionary<string, string?> resolvedParameters)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(resolvedParameters);
        return requirements.NetworkMode == WorkloadNetworkMode.OperatorNetwork
            ? WorkloadNetworkAttachmentGrammar.SplitNames(
                resolvedParameters.GetValueOrDefault(WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter))
            : null;
    }
}
