using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Alerts.Following;

internal sealed class RenamedObjectAlerts(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    MissingReferenceAlerts references,
    BrokenDependencyAlerts dependencies,
    CollapseStuckAlerts collapses,
    CalledRunPolicyAlert calledPolicies) : IFollow<ObjectRenamed>
{
    public Task HandleAsync(ObjectRenamed happened, IEventContext context, CancellationToken ct) => happened.Kind switch
    {
        HomeObjectKind.Device => DeviceAsync(happened.Id, ct),
        HomeObjectKind.Automation or HomeObjectKind.Scene or HomeObjectKind.Dashboard or HomeObjectKind.Helper =>
            ReferencesAsync(happened.Kind, [happened.Id], ct),
        HomeObjectKind.Workflow => WorkflowAsync(happened.Id, ct),
        _ => throw new InvalidOperationException($"No alert shows the name of a {happened.Kind}."),
    };

    private async Task DeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var fingerprint = BrokenDependencyAlerts.FingerprintOf(deviceId).Hash;
        if (await db.AlertRows.AsNoTracking().AnyAsync(row => row.Active && row.Fingerprint == fingerprint, cancellationToken))
            await dependencies.SettleAsync([deviceId], cancellationToken);
        var jobs = await db.DeviceModelJobs.AsNoTracking()
            .Where(job => job.DeviceId == deviceId && job.Kind == DeviceModelJobKinds.Collapse
                && job.Attempts >= CollapseStuckAlerts.Threshold
                && (job.State == DeviceModelJobStates.Queued || job.State == DeviceModelJobStates.Running))
            .Select(job => job.Id).ToListAsync(cancellationToken);
        await collapses.SettleAsync(jobs, null, cancellationToken);
    }

    private async Task ReferencesAsync(HomeObjectKind kind, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var fingerprints = ids.ToDictionary(id => MissingReferenceNotes.FingerprintOf(kind, id).Hash);
        var wanted = fingerprints.Keys.ToArray();
        var open = await db.AlertRows.AsNoTracking().Where(row => row.Active && wanted.Contains(row.Fingerprint))
            .Select(row => row.Fingerprint).ToListAsync(cancellationToken);
        await references.SettleAsync(kind, [.. open.Select(fingerprint => fingerprints[fingerprint])], cancellationToken);
    }

    private async Task WorkflowAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var automations = await ObjectMentions.AutomationsAsync(db, workflowDb, [workflowId], cancellationToken);
        await ReferencesAsync(HomeObjectKind.Automation, automations, cancellationToken);
        var fingerprint = AggregateAlert.Fingerprint(CalledRunPolicyAlert.Kind).Hash;
        if (await db.AlertRows.AsNoTracking().AnyAsync(row => row.Active && row.Fingerprint == fingerprint, cancellationToken))
            await calledPolicies.SettleAsync(cancellationToken);
    }
}
