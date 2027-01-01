using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginCandidateConsent
{
    public static ConsentedDeploymentProfile? AfterCommit(
        ConsentedDeploymentProfile? recorded,
        IReadOnlyCollection<string> candidateCodes,
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
        IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
        bool onlyMissing)
    {
        if (!candidateCodes.Contains(DeploymentGrantPrecedence.DeployCode, StringComparer.Ordinal))
        {
            return recorded;
        }

        var toRecord = onlyMissing
            ? required.Where(entry => recorded?.Workloads.ContainsKey(entry.Key) != true)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
            : required;
        if (toRecord.Count == 0)
        {
            return recorded;
        }

        return ConsentProfileMerge.Widen(recorded, toRecord) is { } widened
            ? ConsentProfileMerge.WithAttachmentNames(widened, WorkloadDeploymentConsent.StagedAttachmentNames(toRecord, attachmentNames))
            : null;
    }
}
