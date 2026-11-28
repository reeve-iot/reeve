using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Workloads.Consent;

internal static class SiblingConsentJoin
{
    private static readonly IReadOnlyDictionary<string, string?> NoValues = new Dictionary<string, string?>(StringComparer.Ordinal);

    internal static async Task<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>> RecordableAsync(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> candidate,
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>? recorded,
        IReadOnlyCollection<Guid> siblingInstanceIds,
        IWorkloadInstanceRepository workloadInstances,
        IWorkloadRequirementsService requirements,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (recorded is null || siblingInstanceIds.Count == 0)
        {
            return candidate;
        }

        var siblings = new List<(string WorkloadId, WorkloadPrivilegeRequirements Desired)>();
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var siblingId in siblingInstanceIds)
        {
            var rows = await workloadInstances.ListByPluginInstanceAsync(siblingId, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows.Where(row => row.State != WorkloadInstanceState.Terminating && candidate.ContainsKey(row.WorkloadId)))
            {
                var read = await requirements.ForParameterEditAsync(row.Id, NoValues, cancellationToken).ConfigureAwait(false);
                if (read is { Status: WorkloadRequirementsStatus.Found, Read: { } facts }
                    && facts.After.TryGetValue(row.WorkloadId, out var desired))
                {
                    siblings.Add((row.WorkloadId, desired));
                }
                else
                {
                    logger.LogWarning(
                        "Could not read the consent requirements of sibling workload row {RowId} ({WorkloadId}); keeping the consent already recorded for it.",
                        row.Id, row.WorkloadId);
                    unreadable.Add(row.WorkloadId);
                }
            }
        }

        return Join(candidate, recorded, siblings, unreadable, logger);
    }

    internal static IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> Join(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> candidate,
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> recorded,
        IReadOnlyList<(string WorkloadId, WorkloadPrivilegeRequirements Desired)> siblings,
        IReadOnlyCollection<string> unreadable,
        ILogger logger)
    {
        var joined = new Dictionary<string, WorkloadPrivilegeRequirements>(candidate, StringComparer.Ordinal);
        foreach (var workloadId in unreadable)
        {
            if (!joined.TryGetValue(workloadId, out var current) || !recorded.TryGetValue(workloadId, out var consented))
            {
                continue;
            }

            if (TypeWorkloadRequirementsJoin.Join(current, consented) is { } kept)
            {
                joined[workloadId] = kept;
            }
            else
            {
                logger.LogWarning(
                    "The consent recorded for workload {WorkloadId} cannot be kept alongside the new requirements; a sibling instance whose requirements could not be read may be held until its own consent.",
                    workloadId);
            }
        }

        foreach (var (workloadId, desired) in siblings)
        {
            if (!joined.TryGetValue(workloadId, out var current)
                || !recorded.TryGetValue(workloadId, out var consented)
                || !consented.Covers(desired, out _))
            {
                continue;
            }

            if (TypeWorkloadRequirementsJoin.Join(current, desired) is { } widened)
            {
                joined[workloadId] = widened;
            }
            else
            {
                logger.LogWarning(
                    "The consent recorded for workload {WorkloadId} cannot also cover a sibling instance's requirements; that sibling is held until its own consent.",
                    workloadId);
            }
        }

        return joined;
    }
}
