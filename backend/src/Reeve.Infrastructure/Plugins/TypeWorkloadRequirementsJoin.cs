using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.Plugins;

internal static class TypeWorkloadRequirementsJoin
{
    internal static IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> JoinJudgedMembers(
        IReadOnlyList<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>> members,
        string pluginTypeId,
        ILogger logger,
        IReadOnlySet<string>? unjoinableWorkloads = null)
    {
        var combined = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal);
        var unjoinable = new HashSet<string>(unjoinableWorkloads ?? new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var member in members)
        {
            foreach (var (id, required) in member)
            {
                if (unjoinable.Contains(id)) continue;
                if (!combined.TryGetValue(id, out var current))
                {
                    combined[id] = required;
                    continue;
                }

                var joined = Join(current, required);
                if (joined is null)
                {
                    combined.Remove(id);
                    unjoinable.Add(id);
                    logger.LogWarning("Could not join judged workload consent requirements for {PluginTypeId}/{WorkloadId}; leaving it unrecorded.", LogValue.Safe(pluginTypeId), id);
                }
                else combined[id] = joined;
            }
        }

        return combined;
    }

    internal static async Task<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>> ReadAsync(
        IReadOnlyList<Guid> orderedInstanceIds, Guid targetId, string pluginTypeId, string version,
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> target,
        IWorkloadInstanceRepository workloadInstances, IWorkloadRequirementsService requirements,
        ILogger logger, CancellationToken cancellationToken)
    {
        var judgedMembers = new List<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>> { target };
        var unjoinable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var otherId in orderedInstanceIds.Where(id => id != targetId))
        {
            var otherRows = await workloadInstances.ListByPluginInstanceAsync(otherId, cancellationToken);
            if (otherRows.Count == 0) continue;
            var read = await requirements.ForUpdateAsync(otherId, version, null, null, cancellationToken);
            if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts })
            {
                logger.LogWarning("Could not read workload consent requirements for {PluginTypeId}/{InstanceId}; leaving its workloads unrecorded.", pluginTypeId, otherId);
                foreach (var id in otherRows.Select(row => row.WorkloadId)) unjoinable.Add(id);
                continue;
            }
            judgedMembers.Add(facts.After);
        }
        return JoinJudgedMembers(judgedMembers, pluginTypeId, logger, unjoinable);
    }

    internal static WorkloadPrivilegeRequirements? Join(WorkloadPrivilegeRequirements left, WorkloadPrivilegeRequirements right)
    {
        if (ModeConflicts(left, right) || StateConflicts(left, right) || VolumesConflict(left, right)) return null;
        return left with
        {
            HostNetwork = left.HostNetwork || right.HostNetwork, Mdns = left.Mdns || right.Mdns,
            Ipv6Required = left.Ipv6Required || right.Ipv6Required, Privileged = left.Privileged || right.Privileged,
            RunAsRoot = left.RunAsRoot || right.RunAsRoot, HostDbus = left.HostDbus || right.HostDbus,
            TunDevice = left.TunDevice || right.TunDevice,
            JoinsDeviceGroups = left.JoinsDeviceGroups || right.JoinsDeviceGroups,
            CallsBackendRest = left.CallsBackendRest || right.CallsBackendRest,
            Capabilities = Union(left.Capabilities, right.Capabilities),
            DevicePaths = Union(left.DevicePaths, right.DevicePaths),
            DeviceResources = Union(left.DeviceResources, right.DeviceResources),
            DbusPaths = Union(left.DbusPaths, right.DbusPaths),
            HostPaths = Union(left.HostPaths, right.HostPaths),
            NodeLocalState = left.NodeLocalState ?? right.NodeLocalState,
            FsGroup = left.FsGroup ?? right.FsGroup,
            AppArmorProfile = left.AppArmorProfile ?? right.AppArmorProfile,
            NetworkMode = left.NetworkMode == WorkloadNetworkMode.Cluster ? right.NetworkMode : left.NetworkMode,
            Volumes = left.Volumes.Concat(right.Volumes).GroupBy(v => v.Id, StringComparer.Ordinal)
                .Select(g => g.First()).ToArray(),
        };
    }

    private static bool ModeConflicts(WorkloadPrivilegeRequirements left, WorkloadPrivilegeRequirements right) =>
        left.Kind != right.Kind || left.UnsupportedPodPatchDigest != right.UnsupportedPodPatchDigest
            || (left.NetworkMode != right.NetworkMode && left.NetworkMode != WorkloadNetworkMode.Cluster
                && right.NetworkMode != WorkloadNetworkMode.Cluster);

    private static bool StateConflicts(WorkloadPrivilegeRequirements left, WorkloadPrivilegeRequirements right) =>
        (left.NodeLocalState is not null && right.NodeLocalState is not null && left.NodeLocalState != right.NodeLocalState)
            || (left.FsGroup is not null && right.FsGroup is not null && left.FsGroup != right.FsGroup)
            || (left.AppArmorProfile is not null && right.AppArmorProfile is not null
                && !string.Equals(left.AppArmorProfile, right.AppArmorProfile, StringComparison.Ordinal));

    private static bool VolumesConflict(WorkloadPrivilegeRequirements left, WorkloadPrivilegeRequirements right) =>
        left.Volumes.Join(right.Volumes, a => a.Id, b => b.Id, (a, b) => (a, b))
            .Any(pair => pair.a.Size != pair.b.Size || pair.a.Criticality != pair.b.Criticality);

    private static HashSet<string> Union(IReadOnlySet<string> left, IReadOnlySet<string> right)
        => left.Union(right, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
}
