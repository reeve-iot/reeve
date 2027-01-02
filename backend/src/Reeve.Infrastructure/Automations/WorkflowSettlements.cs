using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

public sealed class WorkflowSettlements(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IEnumerable<IDeviceReferenceSource> referenceSources,
    IObjectFindings findings,
    IBusinessEvents events,
    ISystemClock clock,
    WorkflowWriteCompanionSlot companions)
{
    private readonly IDeviceReferenceSource[] sources = referenceSources.ToArray();

    internal WorkflowSettlement Promotion(Func<Guid> workflowId, string? unpublishedInputs = null) =>
        Of(workflowId, new WorkflowSettlement.Write.DraftPromoted(unpublishedInputs));

    internal WorkflowSettlement Rewrite(Guid workflowId, Func<string?> previousInputs) =>
        Of(() => workflowId, new WorkflowSettlement.Write.CurrentReplaced(previousInputs));

    internal WorkflowSettlement Removal(Guid workflowId) =>
        Of(() => workflowId, new WorkflowSettlement.Write.Removed());

    internal IWorkflowWriteCompanion RowAnnouncement(Guid workflowId) =>
        new WorkflowRowAnnouncement(db, workflowDb, events, () => workflowId);

    internal IDisposable Accompany(params IWorkflowWriteCompanion[] accompanying) => companions.Accompany(accompanying);

    private WorkflowSettlement Of(Func<Guid> workflowId, WorkflowSettlement.Write write) =>
        new(db, workflowDb, sources, findings, events, clock, workflowId, write);
}
