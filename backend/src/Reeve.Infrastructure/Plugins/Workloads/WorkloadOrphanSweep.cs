using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Plugins.Workloads;

public sealed class WorkloadOrphanSweepOptions
{
    public const string SectionName = "Workloads:OrphanSweep";

    public bool Enabled { get; set; } = true;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

    public int MaxOrphansPerPass { get; set; } = 5;
}

public sealed class WorkloadOrphanSweepState
{
    public HashSet<Guid> SeenLastPass { get; set; } = [];
}

public sealed record WorkloadOrphanFailure(Guid WorkloadInstanceId, Exception Cause);

public sealed record WorkloadOrphanSweepResult(
    IReadOnlyList<Guid> Observed,
    IReadOnlyList<Guid> TornDown,
    IReadOnlyList<WorkloadOrphanFailure> Failed,
    bool Refused)
{
    public static readonly WorkloadOrphanSweepResult Nothing = new([], [], [], Refused: false);
}

public sealed class WorkloadOrphanSweep(
    WorkloadsDbContext workloadsDbContext,
    ReeveDbContext dbContext,
    IWorkloadLifecycleService workloadLifecycle,
    IWorkloadInstanceRepository workloadInstances,
    IAuditWriter auditWriter,
    WorkloadOrphanSweepState state,
    IOptions<WorkloadOrphanSweepOptions> options,
    ILogger<WorkloadOrphanSweep> logger)
{
    public async Task<WorkloadOrphanSweepResult> SweepAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled)
        {
            state.SeenLastPass = [];
            return WorkloadOrphanSweepResult.Nothing;
        }

        var pluginOwners = await dbContext.PluginInstances.AsNoTracking()
            .Select(instance => instance.Id).ToListAsync(ct).ConfigureAwait(false);
        var applicationOwners = await dbContext.WorkloadApplications.AsNoTracking()
            .Select(application => application.Id).ToListAsync(ct).ConfigureAwait(false);
        var owners = pluginOwners.Concat(applicationOwners).ToList();
        if (owners.Count == 0)
        {
            logger.LogWarning(
                "Orphaned-workload sweep refused: there is no plugin instance and no application, so every workload row "
                + "would read as orphaned. Nothing was torn down.");
            return Refuse();
        }

        var orphans = await workloadsDbContext.WorkloadInstances.AsNoTracking()
            .Where(workload => workload.State != WorkloadInstanceState.Terminating
                && !owners.Contains(workload.GroupInstanceId))
            .OrderBy(workload => workload.Id)
            .Select(workload => new OrphanRow(
                workload.Id, workload.GroupInstanceId, workload.GroupId, workload.WorkloadId, workload.State))
            .ToListAsync(ct).ConfigureAwait(false);

        var observed = orphans.Select(orphan => orphan.WorkloadInstanceId).ToList();
        if (orphans.Count > options.Value.MaxOrphansPerPass)
        {
            logger.LogWarning(
                "Orphaned-workload sweep refused: {OrphanCount} rows name a missing plugin instance or application, over the "
                + "cap of {Cap}. Reporting them and tearing nothing down: {WorkloadInstanceIds}.",
                orphans.Count, options.Value.MaxOrphansPerPass, string.Join(", ", observed));
            return Refuse(observed);
        }

        var confirmed = orphans.Where(orphan => state.SeenLastPass.Contains(orphan.WorkloadInstanceId)).ToList();
        state.SeenLastPass = [.. observed];

        var tornDown = new List<Guid>();
        var failed = new List<WorkloadOrphanFailure>();
        foreach (var orphan in confirmed)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var (converged, started) = await RemoveOrphanAsync(orphan, ct).ConfigureAwait(false);
                if (!converged)
                {
                    failed.Add(Failure(orphan, "other writes kept changing it"));
                }
                else if (started)
                {
                    await RecordTornDownAsync(orphan, tornDown, ct).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed.Add(Failure(orphan, exception.Message, exception));
            }
        }

        return new WorkloadOrphanSweepResult(observed, tornDown, failed, Refused: false);
    }

    private async Task<(bool Converged, bool Started)> RemoveOrphanAsync(OrphanRow orphan, CancellationToken ct)
    {
        var groupRows = await workloadInstances.ListByPluginInstanceAsync(orphan.ModuleInstanceId, ct).ConfigureAwait(false);
        var rowIds = groupRows.Select(row => row.Id).ToArray();
        var started = false;
        var converged = rowIds.Length == 0 || await WorkloadInstanceWriteRetry.ExecuteAsync(
            workloadInstances,
            rowIds,
            async () =>
            {
                started = false;
                if (await dbContext.PluginInstances.AsNoTracking()
                        .AnyAsync(instance => instance.Id == orphan.ModuleInstanceId, ct).ConfigureAwait(false)
                    || await dbContext.WorkloadApplications.AsNoTracking()
                        .AnyAsync(application => application.Id == orphan.ModuleInstanceId, ct).ConfigureAwait(false))
                {
                    return true;
                }

                var currentRows = await workloadInstances.ListByPluginInstanceAsync(orphan.ModuleInstanceId, ct)
                    .ConfigureAwait(false);
                if (currentRows.Count == 0)
                {
                    return true;
                }

                await workloadLifecycle
                    .BeginUninstallAsync(orphan.ModuleInstanceId, WorkloadRetention.RetainAll, ct)
                    .ConfigureAwait(false);
                started = true;
                var freshRows = await workloadInstances.ListByPluginInstanceAsync(orphan.ModuleInstanceId, ct)
                    .ConfigureAwait(false);
                foreach (var row in freshRows)
                {
                    await workloadInstances.ReloadAsync(row.Id, ct).ConfigureAwait(false);
                }

                freshRows = await workloadInstances.ListByPluginInstanceAsync(orphan.ModuleInstanceId, ct)
                    .ConfigureAwait(false);
                return freshRows.All(row => row.IsReconcileFrozen || row.State == WorkloadInstanceState.Terminating);
            },
            ct).ConfigureAwait(false);

        return (converged, started);
    }

    private async Task RecordTornDownAsync(OrphanRow orphan, List<Guid> tornDown, CancellationToken ct)
    {
        await auditWriter.WriteAsync(
            new ApplicationAuditEntry(
                ActorUserId: null,
                Action: "workload.orphan.torn_down",
                EntityType: "WorkloadInstance",
                EntityId: orphan.WorkloadInstanceId,
                Metadata: new
                {
                    PluginInstanceId = orphan.ModuleInstanceId,
                    orphan.ModuleId,
                    orphan.WorkloadId,
                    ObservedState = orphan.State.ToString(),
                }),
            ct).ConfigureAwait(false);
        tornDown.Add(orphan.WorkloadInstanceId);
        logger.LogWarning(
            "Orphaned-workload sweep tore down {WorkloadInstanceId} ({ModuleId}/{WorkloadId}, {State}): "
            + "its owner {OwnerId}, a plugin instance or application, was absent on two consecutive passes.",
            orphan.WorkloadInstanceId, orphan.ModuleId, orphan.WorkloadId, orphan.State,
            orphan.ModuleInstanceId);
    }

    private static WorkloadOrphanFailure Failure(OrphanRow orphan, string reason, Exception? cause = null) =>
        new(orphan.WorkloadInstanceId, new InvalidOperationException(
            $"Workload {orphan.WorkloadId} of {orphan.ModuleId} ({orphan.WorkloadInstanceId}): {reason}", cause));

    private WorkloadOrphanSweepResult Refuse(IReadOnlyList<Guid>? observed = null)
    {
        state.SeenLastPass = [];
        return new WorkloadOrphanSweepResult(observed ?? [], [], [], Refused: true);
    }

    private sealed record OrphanRow(
        Guid WorkloadInstanceId, Guid ModuleInstanceId, string ModuleId, string WorkloadId,
        WorkloadInstanceState State);
}
