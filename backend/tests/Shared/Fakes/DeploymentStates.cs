using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Tests.Shared;

internal static class DeploymentStates
{
    public static DeploymentState Of(
        IEnumerable<DeployedApplication>? applications = null,
        IEnumerable<DeployedWorkload>? workloads = null,
        IEnumerable<InstalledGroup>? groups = null,
        IEnumerable<ActiveRetainedVolume>? retainedVolumes = null,
        IEnumerable<DeployedPool>? pools = null) =>
        new(applications ?? [], workloads ?? [], groups ?? [], retainedVolumes ?? [], pools ?? []);

    public static DeployedWorkload Deployed(this WorkloadInstance row) => new(
        row.Id, row.GroupInstanceId, row.GroupId, row.WorkloadId, row.State,
        row.State == WorkloadInstanceState.Failed ? row.StateMessage : null, row.Provider, row.LastTransitionAtUtc);
}
