using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed class MissingReferenceAlerts(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    EfAlertRegistry alerts,
    ISystemClock clock) : IFollow<MissingReferencesChanged>, IFollow<ObjectRemoved>, IFollow<DeviceRemoved>, IFollow<AutomationHoldsChanged>
{
    public const string AutomationKind = MissingReferenceNotes.AutomationKind;
    public const string SceneKind = MissingReferenceNotes.SceneKind;
    public const string DashboardKind = MissingReferenceNotes.DashboardKind;

    Task IFollow<MissingReferencesChanged>.HandleAsync(MissingReferencesChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(happened.Kind, happened.Ids, ct);

    Task IFollow<ObjectRemoved>.HandleAsync(ObjectRemoved happened, IEventContext context, CancellationToken ct) =>
        SettleRemovedAsync(happened.Kind, happened.Ids, ct);

    async Task IFollow<DeviceRemoved>.HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct)
    {
        var mentions = await ObjectMentions.BesideAutomationsAsync(db, HomeObjectKind.Device, happened.Ids(), ct).ConfigureAwait(false);
        foreach (var (mentioning, objects) in mentions)
            await SettleAsync(mentioning, objects, ct).ConfigureAwait(false);
    }

    Task IFollow<AutomationHoldsChanged>.HandleAsync(AutomationHoldsChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(HomeObjectKind.Automation, happened.AutomationIds, ct);

    internal async Task SettleAsync(HomeObjectKind kind, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToArray();
        if (wanted.Length == 0) return;
        var now = clock.UtcNow;
        var raises = await MissingReferenceNotes.DeriveAsync(db, workflowDb, kind, wanted, now, cancellationToken).ConfigureAwait(false);
        var clears = wanted.Where(id => !raises.ContainsKey(id)).Select(id => MissingReferenceNotes.FingerprintOf(kind, id).Hash).ToArray();
        await alerts.SettleWithinAsync([.. raises.Values], clears, now, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SettleAllAsync(HomeObjectKind.Automation, db.Automations.Select(item => item.Id), "automationId", cancellationToken)
            .ConfigureAwait(false);
        await SettleAllAsync(HomeObjectKind.Scene, db.Scenes.Select(item => item.Id), "sceneId", cancellationToken).ConfigureAwait(false);
        await SettleAllAsync(HomeObjectKind.Dashboard, db.SharedDashboards.Select(item => item.Id), "dashboardId", cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SettleAllAsync(HomeObjectKind kind, IQueryable<Guid> existing, string parameter,
        CancellationToken cancellationToken)
    {
        var ids = await existing.ToListAsync(cancellationToken).ConfigureAwait(false);
        var code = kind switch
        {
            HomeObjectKind.Automation => AutomationKind,
            HomeObjectKind.Scene => SceneKind,
            _ => DashboardKind,
        };
        var open = await OpenAlertSubjects.ReadAsync(db, code, parameter, cancellationToken).ConfigureAwait(false);
        await SettleAsync(kind, [.. ids, .. open], cancellationToken).ConfigureAwait(false);
    }

    private async Task SettleRemovedAsync(HomeObjectKind kind, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var mentions = await ObjectMentions.OfAsync(db, workflowDb, kind, ids, cancellationToken).ConfigureAwait(false);
        foreach (var (mentioning, objects) in mentions)
        {
            Guid[] removed = mentioning == kind ? [.. ids] : [];
            await SettleAsync(mentioning, [.. objects, .. removed], cancellationToken).ConfigureAwait(false);
        }
    }
}
