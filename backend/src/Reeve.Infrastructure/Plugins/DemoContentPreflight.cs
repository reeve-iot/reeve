using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IDemoContentPreflight
{
    Task<DemoContentPreflightResponse> CheckAsync(CancellationToken cancellationToken);
}

public sealed class DemoContentPreflight(
    ReeveDbContext dbContext,
    WorkloadsDbContext workloadsDbContext,
    IResourceIndexService resourceIndexService,
    IFeatureConfig<IndexesConfig> indexesConfig,
    IDemoWorkloadPreflight workloadPreflight,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    Func<Pools.Clients.IPoolClientRoster> pools,
    ILogger<DemoContentPreflight> logger) : IDemoContentPreflight
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    public async Task<DemoContentPreflightResponse> CheckAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        try
        {
            return await CheckCoreAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The demo-content preflight did not finish within {Seconds:0} s.", Deadline.TotalSeconds);
            throw new TimeoutException($"The demo-content check did not finish within {Deadline.TotalSeconds:0} s.");
        }
    }

    private async Task<DemoContentPreflightResponse> CheckCoreAsync(CancellationToken cancellationToken)
    {
        if (await VirtualDevicesRelease.FindInstanceAsync(dbContext, cancellationToken) is { } instance)
        {
            return await JudgeInstanceAsync(instance.Id, cancellationToken).ConfigureAwait(false);
        }

        var administratorId = await VirtualDevicesRelease.FindInstallingAdministratorAsync(dbContext, cancellationToken);
        if (administratorId == Guid.Empty)
        {
            return NotReady("No built-in administrator exists to authorize the virtual-devices plugin install.");
        }

        if (await FindPoolBlockerAsync(cancellationToken) is { } poolBlocker)
        {
            return poolBlocker;
        }

        if (await VirtualDevicesRelease.FindInstallationAsync(dbContext, cancellationToken) is { } installed)
        {
            return await JudgeAsync(installed.RepositoryId, installed.InstalledVersion, cancellationToken).ConfigureAwait(false);
        }

        var officialIndexId = await VirtualDevicesRelease.FindOfficialIndexAsync(dbContext, indexesConfig, cancellationToken);
        if (officialIndexId == Guid.Empty)
        {
            return NotReady("The official plugin index is not configured, so the virtual-devices plugin cannot be installed.");
        }

        return await JudgeLatestAsync(administratorId, officialIndexId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DemoContentPreflightResponse> JudgeInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var workloads = await workloadsDbContext.WorkloadInstances
            .AsNoTracking()
            .Where(workload => workload.GroupInstanceId == instanceId)
            .ToListAsync(cancellationToken);
        if (workloads.Count == 0)
        {
            return NotReady("The Virtual Devices plugin is installed, but its simulator workload has not been created yet.");
        }

        return VirtualDevicesRelease.DescribeUnhealthyWorkloads(workloads) is { } unhealthy
            ? NotReady($"The Virtual Devices plugin is installed, but its simulator is not healthy: {unhealthy}.")
            : new DemoContentPreflightResponse(Ready: true);
    }

    private async Task<DemoContentPreflightResponse> JudgeLatestAsync(
        Guid administratorId,
        Guid officialIndexId,
        CancellationToken cancellationToken)
    {
        var latest = await FindLatestAsync(officialIndexId, cancellationToken);
        if (latest.RepositoryId is null)
        {
            if (await IsFirstLoadRunningAsync(officialIndexId, cancellationToken))
            {
                return NotReady("Reeve is loading the plugin list for the first time.", DemoContentBlockers.PluginListLoading);
            }

            try
            {
                await resourceIndexService.SyncIndexAsync(administratorId, officialIndexId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Syncing the official plugin index for the demo-content preflight failed.");
                return NotReady($"Syncing the official plugin index failed: {ex.Message}");
            }

            latest = await FindLatestAsync(officialIndexId, cancellationToken);
            if (latest.RepositoryId is null)
            {
                return NotReady("The official plugin index does not advertise the virtual-devices plugin.");
            }
        }

        if (latest.Version is null)
        {
            return NotReady($"No virtual-devices release in the official index runs on this backend: {latest.Refusal}");
        }

        return await JudgeAsync(latest.RepositoryId.Value, latest.Version, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DemoContentPreflightResponse?> FindPoolBlockerAsync(CancellationToken cancellationToken)
    {
        var known = await dbContext.PluginPools.AsNoTracking()
            .Select(pool => new { pool.Id, pool.Name, pool.IsDefault })
            .ToListAsync(cancellationToken);
        if (known.Count == 0)
        {
            return NotReady("Demo devices run in a plugin pool, and none is deployed yet.", DemoContentBlockers.NoPluginPool);
        }

        var assigned = await dbContext.PluginPoolAssignments.AsNoTracking()
            .Where(assignment => assignment.PluginTypeId == VirtualDevicesRelease.PluginTypeId)
            .Select(assignment => assignment.PoolId)
            .SingleOrDefaultAsync(cancellationToken);
        var target = known.SingleOrDefault(pool => assigned is null ? pool.IsDefault : pool.Id == assigned);
        if (target is null)
        {
            return NotReady("Demo devices run in the default plugin pool, and no pool is the default.", DemoContentBlockers.PluginPoolNotReady);
        }

        return pools().Connected().Any(pool => string.Equals(pool.PoolId, target.Id, StringComparison.Ordinal))
            ? null
            : NotReady($"The plugin pool '{target.Name}' is not running yet.", DemoContentBlockers.PluginPoolNotReady);
    }

    private async Task<bool> IsFirstLoadRunningAsync(Guid officialIndexId, CancellationToken cancellationToken) =>
        await dbContext.ResourceIndexes.AnyAsync(
            index => index.Id == officialIndexId && index.Enabled && index.LastSyncedAtUtc == null, cancellationToken)
        || await dbContext.PluginRepositories.AnyAsync(
            repository => repository.OwnerIndexId == officialIndexId && repository.IsEnabled && repository.LastSyncedAtUtc == null,
            cancellationToken);

    private Task<VirtualDevicesRelease.LatestLoadable> FindLatestAsync(Guid officialIndexId, CancellationToken cancellationToken) =>
        VirtualDevicesRelease.FindLatestAsync(
            dbContext, officialIndexId, release => VirtualDevicesRelease.HostRefusal(release, hostRuntime), cancellationToken);

    private async Task<DemoContentPreflightResponse> JudgeAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var blocker = await workloadPreflight.FindBlockerAsync(repositoryId, version, cancellationToken).ConfigureAwait(false);
        return blocker is null ? new DemoContentPreflightResponse(Ready: true) : NotReady(blocker);
    }

    private static DemoContentPreflightResponse NotReady(string reason, string? blocker = null) => new(Ready: false, reason, blocker);
}
