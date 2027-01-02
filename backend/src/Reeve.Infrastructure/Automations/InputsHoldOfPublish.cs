using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class InputsHoldOfPublish(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    ISystemClock clock,
    IBusinessEvents events,
    Guid workflowId,
    string? previousInputs) : IWorkflowWriteCompanion
{
    public CascadeValidationResult? Cascade { get; private set; }

    public bool TakesPartIn(WorkflowWriteIntent? intent) => intent is null;

    public async Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken)
    {
        var draft = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == workflowId)
            .Join(workflowDb.WorkflowVersions, workflow => workflow.DraftVersionId, version => (Guid?)version.Id,
                (_, version) => new { version.Id, version.InputParametersJson })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (draft is null || WorkflowInputSignatureChange.Between(previousInputs, draft.InputParametersJson).IsEmpty)
            return _ => Task.CompletedTask;

        await DeviceModelLock.TakeAsync(db, cancellationToken).ConfigureAwait(false);
        return token => PlaceWhenCurrentAsync(draft.Id, token);
    }

    private async Task PlaceWhenCurrentAsync(Guid draftId, CancellationToken cancellationToken)
    {
        if (!await workflowDb.Workflows.AsNoTracking()
                .AnyAsync(workflow => workflow.Id == workflowId && workflow.CurrentVersionId == draftId, cancellationToken)
                .ConfigureAwait(false))
            return;

        var held = await AutomationHoldSettlement
            .PlaceWorkflowInputsAsync(db, events, workflowId, previousInputs, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        Cascade = held.Count == 0 ? null : new CascadeValidationResult(true, held);
    }
}
