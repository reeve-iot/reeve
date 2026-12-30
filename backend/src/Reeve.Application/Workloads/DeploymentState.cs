using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Application.Workloads;

public sealed record DeployedApplication(Guid Id, string TypeId, bool IsEnabled, DateTimeOffset CreatedAtUtc);

public sealed record DeployedWorkload(
    Guid Id,
    Guid GroupInstanceId,
    string GroupId,
    string WorkloadId,
    WorkloadInstanceState State,
    string? FailureMessage,
    WorkloadProviderId? Provider,
    DateTimeOffset LastTransitionAtUtc);

public sealed record InstalledGroup(string GroupId, string SourceKey, string? InstalledVersion);

public sealed record ActiveRetainedVolume(Guid Id, string VolumeId, string ResourceName, Guid? ClaimedByWorkloadInstanceId);

public sealed record DeployedPool(string Id, Guid? ApplicationId, int RequiredProcesses, int Replicas);

public sealed class DeploymentState(
    IEnumerable<DeployedApplication> applications,
    IEnumerable<DeployedWorkload> workloads,
    IEnumerable<InstalledGroup> groups,
    IEnumerable<ActiveRetainedVolume> retainedVolumes,
    IEnumerable<DeployedPool> pools)
{
    private readonly FrozenDictionary<Guid, DeployedApplication> applications = applications.ToFrozenDictionary(row => row.Id);
    private readonly FrozenDictionary<Guid, DeployedWorkload> workloadsById = workloads.ToFrozenDictionary(row => row.Id);
    private readonly ILookup<Guid, DeployedWorkload> workloadsByGroupInstance = workloads.ToLookup(row => row.GroupInstanceId);
    private readonly FrozenDictionary<string, InstalledGroup> groups =
        groups.ToFrozenDictionary(row => row.GroupId, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<DeployedWorkload> Workloads => workloadsById.Values;

    public ImmutableArray<ActiveRetainedVolume> RetainedVolumes { get; } = [.. retainedVolumes];

    public ImmutableArray<DeployedPool> Pools { get; } = [.. pools];

    public DeployedApplication? Application(Guid applicationId) => applications.GetValueOrDefault(applicationId);

    public IEnumerable<DeployedApplication> ApplicationsOfType(string typeId) =>
        applications.Values.Where(row => row.TypeId == typeId);

    public DeployedApplication? ApplicationOfType(string typeId) =>
        ApplicationsOfType(typeId).OrderBy(row => row.CreatedAtUtc).FirstOrDefault();

    public DeployedWorkload? Workload(Guid workloadInstanceId) => workloadsById.GetValueOrDefault(workloadInstanceId);

    public IReadOnlyList<DeployedWorkload> WorkloadsOf(Guid groupInstanceId) => [.. workloadsByGroupInstance[groupInstanceId]];

    public InstalledGroup? Group(string groupId) => groups.GetValueOrDefault(groupId);
}
