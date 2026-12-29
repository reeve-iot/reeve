using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Workloads.Deployments;

internal sealed record StoredDeployments(
    List<DeployedApplication> Applications,
    List<DeployedWorkload> Workloads,
    List<InstalledGroup> Groups,
    List<ActiveRetainedVolume> RetainedVolumes,
    List<DeployedPool> Pools);

public static class DeploymentsConfigGroup
{
    public static IServiceCollection AddDeploymentsConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<StoredDeployments, DeploymentState>(
            ConfigGroup.Deployments,
            (read, ct) => LoadAsync(read.Db, read.Workloads, ct),
            (stored, _) => new DeploymentState(
                stored.Applications, stored.Workloads, stored.Groups, stored.RetainedVolumes, stored.Pools));

    internal static async Task<StoredDeployments> LoadAsync(
        ReeveDbContext db, WorkloadsDbContext workloads, CancellationToken cancellationToken)
    {
        var applications = await db.WorkloadApplications.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new DeployedApplication(row.Id, row.TypeId, row.IsEnabled, row.CreatedAtUtc))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var instances = await workloads.WorkloadInstances.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.GroupInstanceId,
                row.GroupId,
                row.WorkloadId,
                row.State,
                FailureMessage = row.State == WorkloadInstanceState.Failed ? row.StateMessage : null,
                row.Provider,
                row.LastTransitionAtUtc,
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var groups = await workloads.WorkloadGroups.AsNoTracking().OrderBy(row => row.GroupId)
            .Select(row => new InstalledGroup(row.GroupId, row.SourceKey, row.InstalledVersion))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var volumes = await workloads.RetainedVolumes.AsNoTracking()
            .Where(row => row.ReattachedAtUtc == null && row.PurgedAtUtc == null)
            .OrderBy(row => row.Id)
            .Select(row => new ActiveRetainedVolume(row.Id, row.VolumeId, row.ResourceName, row.ClaimedByWorkloadInstanceId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var pools = await db.PluginPools.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new DeployedPool(row.Id, row.ApplicationId, row.RequiredProcesses, row.Replicas))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new StoredDeployments(
            applications,
            [.. instances.Select(row => new DeployedWorkload(
                row.Id, row.GroupInstanceId, row.GroupId, row.WorkloadId, row.State, row.FailureMessage, row.Provider,
                row.LastTransitionAtUtc))],
            groups,
            volumes,
            pools);
    }
}
