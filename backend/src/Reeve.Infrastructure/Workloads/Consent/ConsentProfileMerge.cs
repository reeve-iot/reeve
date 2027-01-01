using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Workloads.Consent;

internal static class ConsentProfileMerge
{
    public static ConsentedDeploymentProfile? Widen(
        ConsentedDeploymentProfile? profile, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required)
    {
        var recorded = profile?.Workloads;
        var merged = new Dictionary<string, WorkloadPrivilegeRequirements>(
            recorded ?? new Dictionary<string, WorkloadPrivilegeRequirements>(), StringComparer.Ordinal);
        var widened = false;
        foreach (var (workloadId, requirements) in required)
        {
            if (recorded is not null
                && recorded.TryGetValue(workloadId, out var consented)
                && consented.Covers(requirements, out _))
            {
                continue;
            }

            merged[workloadId] = requirements;
            widened = true;
        }

        return (widened, profile) switch
        {
            (false, _) => profile,
            (true, null) => new ConsentedDeploymentProfile(merged),
            (true, { } existing) => existing with { Workloads = merged },
        };
    }

    public static ConsentedDeploymentProfile WithAttachmentNames(
        ConsentedDeploymentProfile profile, IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames)
    {
        var merged = new Dictionary<string, IReadOnlyList<string>>(profile.AttachmentNames, StringComparer.Ordinal);
        foreach (var (workloadId, names) in attachmentNames)
        {
            if (names.Count == 0)
            {
                merged.Remove(workloadId);
            }
            else
            {
                merged[workloadId] = names;
            }
        }

        return SameAttachmentNames(profile.AttachmentNames, merged) ? profile : profile with { AttachmentNames = merged };
    }

    private static bool SameAttachmentNames(
        IReadOnlyDictionary<string, IReadOnlyList<string>> left, IReadOnlyDictionary<string, IReadOnlyList<string>> right)
        => left.Count == right.Count
            && left.All(entry => right.TryGetValue(entry.Key, out var names) && names.SequenceEqual(entry.Value, StringComparer.Ordinal));
}
