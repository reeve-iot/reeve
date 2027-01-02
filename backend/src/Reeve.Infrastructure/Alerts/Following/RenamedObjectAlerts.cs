using Microsoft.EntityFrameworkCore;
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
        HomeObjectKind.Device => DeviceAsync(happened.Id, context, ct),
        HomeObjectKind.Helper => HelperAsync(happened.Id, ct),
        HomeObjectKind.Automation or HomeObjectKind.Scene or HomeObjectKind.Dashboard =>
            ReferencesAsync(happened.Kind, [happened.Id], ct),
        HomeObjectKind.Workflow => WorkflowAsync(happened.Id, ct),
        _ => throw new InvalidOperationException($"No alert shows the name of a {happened.Kind}."),
    };

    private async Task DeviceAsync(Guid deviceId, IEventContext context, CancellationToken cancellationToken)
    {
        await dependencies.SettleNamingAsync([deviceId], cancellationToken);
        var readers = await ObjectMentions.HelpersAsync(db, [deviceId], cancellationToken);
        await ReferencesAsync(HomeObjectKind.Helper, readers, cancellationToken);
        await collapses.FollowRenameAsync(deviceId, context, cancellationToken);
    }

    private async Task HelperAsync(Guid helperId, CancellationToken cancellationToken)
    {
        var readers = await ObjectMentions.HelpersAsync(db, [helperId], cancellationToken);
        await ReferencesAsync(HomeObjectKind.Helper, [helperId, .. readers], cancellationToken);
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
