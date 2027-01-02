using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Alerts.Following;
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
        internal sealed record DraftPromoted(string? UnpublishedInputs) : Write;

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
        var before = await FactsAsync(id, cancellationToken).ConfigureAwait(false);
        if (settle is not null)
            await findings.LockAsync(cancellationToken).ConfigureAwait(false);

        return async token =>
        {
            if (settle is not null)
                await settle(token).ConfigureAwait(false);
            await AnnounceAsync(id, before, token).ConfigureAwait(false);
        };
    }

    private sealed record Facts(Guid? CurrentVersionId, bool HasPolicy, bool CarriesBlock);

    private async Task<Facts?> FactsAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == id)
            .Select(workflow => new
            {
                workflow.CurrentVersionId,
                HasPolicy = workflow.ExecutionTimeoutSeconds != null || workflow.RetryPolicyJson != null,
                Definition = workflow.CurrentVersion == null ? null : workflow.CurrentVersion.DefinitionJson,
            })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : new Facts(row.CurrentVersionId, row.HasPolicy, HoldsBlock(row.Definition));
    }

    private static bool HoldsBlock(string? definition) =>
        definition is not null && (definition.Contains("SubWorkflow", StringComparison.OrdinalIgnoreCase)
            || WorkflowScriptingSwitch.Holds(definition));

    private async Task AnnounceAsync(Guid id, Facts? before, CancellationToken cancellationToken)
    {
        var after = written is Write.Removed ? null : await FactsAsync(id, cancellationToken).ConfigureAwait(false);
        if (FactsMatter(before, after))
            events.Raise(db, new WorkflowFactsChanged([id]));
        if (written is Write.Removed)
            events.Raise(db, new ObjectRemoved(HomeObjectKind.Workflow, [id]));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool FactsMatter(Facts? before, Facts? after) =>
        before?.CurrentVersionId != after?.CurrentVersionId
        && new[] { before, after }.Any(facts => facts is { CarriesBlock: true } or { HasPolicy: true });

    private async Task<Func<CancellationToken, Task>?> OfPromotionAsync(
        Guid id, Write.DraftPromoted promoted, CancellationToken cancellationToken)
    {
        var versions = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == id)
            .Select(workflow => new { workflow.CurrentVersion, workflow.DraftVersion })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (versions?.DraftVersion is not { } draft || TextOf(draft) == TextOf(versions.CurrentVersion))
            return null;

        var replaced = versions.CurrentVersion is { } current
            ? current.InputParametersJson
            : promoted.UnpublishedInputs ?? draft.InputParametersJson;
        return async token =>
        {
            if (await CurrentVersionIdAsync(id, token).ConfigureAwait(false) == draft.Id)
                await SettleAsync(id, new(id, replaced), token).ConfigureAwait(false);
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
        await MissingReferenceNotes.NoteAsync(db, workflowDb, events, HomeObjectKind.Automation, automationIds, now, cancellationToken)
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
