using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class WorkflowSettlement(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IReadOnlyList<IDeviceReferenceSource> sources,
    IObjectFindings findings,
    IBusinessEvents events,
    ISystemClock clock,
    Func<Guid> workflowId,
    WorkflowSettlement.Write written) : IWorkflowWriteCompanion
{
    private const string WorkflowObjectType = "workflow";
    private const string AutomationObjectType = "automation";

    internal abstract record Write
    {
        internal sealed record DraftPromoted(string? PreviousInputs) : Write;

        internal sealed record CurrentReplaced(Func<string?> PreviousInputs) : Write;

        internal sealed record Removed : Write;
    }

    public CascadeValidationResult? Cascade { get; private set; }

    public bool TakesPartIn(WorkflowWriteIntent? intent) => intent is null;

    public async Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken)
    {
        var id = workflowId();
        var settle = written switch
        {
            Write.DraftPromoted promoted => await OfPromotionAsync(id, promoted, cancellationToken).ConfigureAwait(false),
            Write.CurrentReplaced replaced => token => SettleAsync(id, new(id, replaced.PreviousInputs()), token),
            Write.Removed => await OfRemovalAsync(id, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"The write {written.GetType().Name} of a workflow has no settlement."),
        };
        if (settle is null)
            return _ => Task.CompletedTask;

        await findings.LockAsync(cancellationToken).ConfigureAwait(false);
        return settle;
    }

    private async Task<Func<CancellationToken, Task>?> OfPromotionAsync(
        Guid id, Write.DraftPromoted promoted, CancellationToken cancellationToken)
    {
        var versions = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == id)
            .Select(workflow => new { workflow.CurrentVersion, workflow.DraftVersion })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (versions?.DraftVersion is not { } draft || TextOf(draft) == TextOf(versions.CurrentVersion))
            return null;

        return async token =>
        {
            if (await CurrentVersionIdAsync(id, token).ConfigureAwait(false) == draft.Id)
                await SettleAsync(id, new(id, promoted.PreviousInputs), token).ConfigureAwait(false);
        };
    }

    private async Task<Func<CancellationToken, Task>?> OfRemovalAsync(Guid id, CancellationToken cancellationToken) =>
        await CurrentVersionIdAsync(id, cancellationToken).ConfigureAwait(false) is null
            ? null
            : token => SettleAsync(id, null, token);

    private static (string, string?, string?)? TextOf(WorkflowVersion? version) =>
        version is null ? null : (version.DefinitionJson, version.InputParametersJson, version.OutputParametersJson);

    private Task<Guid?> CurrentVersionIdAsync(Guid id, CancellationToken cancellationToken) =>
        workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == id)
            .Select(workflow => workflow.CurrentVersionId).SingleOrDefaultAsync(cancellationToken);

    private async Task SettleAsync(Guid id, AutomationHoldSettlement.InputsPublish? publish, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var workflowIds = (await CurrentWorkflowVersions.CallersOfAsync(workflowDb, id, cancellationToken).ConfigureAwait(false))
            .Append(id).ToArray();
        var automationIds = await db.Automations.AsNoTracking().Where(automation => workflowIds.Contains(automation.WorkflowId))
            .Select(automation => automation.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        FindingObject[] objects =
        [
            .. workflowIds.Select(workflow => new FindingObject(WorkflowObjectType, workflow)),
            .. automationIds.Select(automation => new FindingObject(AutomationObjectType, automation)),
        ];
        var references = await ReadReferencesAsync(objects, cancellationToken).ConfigureAwait(false);
        await findings.SettleAsync(objects, references, now, cancellationToken).ConfigureAwait(false);
        var settlement = await AutomationHoldSettlement
            .SettleDetailedAsync(db, events, automationIds, HoldSettling.PlaceAndLift, now, cancellationToken, publish)
            .ConfigureAwait(false);
        Cascade = CascadeOf(settlement);
    }

    private async Task<IReadOnlyList<DeviceReference>> ReadReferencesAsync(
        IReadOnlyCollection<FindingObject> objects, CancellationToken cancellationToken)
    {
        var references = new List<DeviceReference>();
        var idsByType = objects.ToLookup(item => item.ObjectType, item => item.ObjectId);
        foreach (var source in sources.Where(source => idsByType.Contains(source.ObjectType)))
            references.AddRange(await source.ReadForObjectsAsync([.. idsByType[source.ObjectType]], cancellationToken).ConfigureAwait(false));
        return references;
    }

    private static CascadeValidationResult? CascadeOf(AutomationHoldSettlement.Settlement settlement)
    {
        var held = settlement.Plans
            .Where(plan => plan.Automation.IsEnabled)
            .Select(plan => plan.NewHoldOf(AutomationDisabledReasons.WorkflowInputsChanged) is { } hold
                ? new DisabledAutomationInfo(plan.Automation.Id, plan.Automation.Name, hold.Detail!)
                : null)
            .OfType<DisabledAutomationInfo>().ToArray();
        return held.Length == 0 ? null : new CascadeValidationResult(true, held);
    }
}
