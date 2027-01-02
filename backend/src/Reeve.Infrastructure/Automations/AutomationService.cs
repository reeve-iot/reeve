using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Application.Abstractions;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Application.Automations;
using Reeve.Application.Common;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

using ReeveWorkflow.Abstractions;
using CanonicalCapabilityCatalog = Reeve.Contracts.Devices.Canonical.Generated.CanonicalCapabilityCatalog;
using CanonicalPropertyKey = Reeve.Contracts.Devices.Canonical.CanonicalPropertyKey;
using CanonicalChannelMembers = Reeve.Contracts.Devices.Canonical.CanonicalChannelMembers;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;
using CapabilityKind = Reeve.Contracts.Devices.Canonical.CapabilityKind;
using DeclaredChannelNumbersHelper = Reeve.Contracts.Devices.Canonical.DeclaredChannelNumbersHelper;
namespace Reeve.Infrastructure.Automations;

public sealed class AutomationService(
    ReeveDbContext db,
    Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig> homeConfig,
    WorkflowDbContext workflowDb,
    ISystemClock clock,
    TriggerConfigProtector triggerConfigProtector,
    TriggerStateConditionRegistry stateConditions,
    IObjectFindings findings,
    IBusinessEvents events,
    Reeve.Application.Auditing.IAuditWriter auditWriter,
    IMachineRunStore machineRuns) : IAutomationService
{
    private const string WebhookTriggerTypeId = "Webhook";
    private const string AutomationObjectType = "automation";

    private readonly AutomationAuditTrail audit = new(auditWriter);
    private readonly AutomationInputReferenceSource inputReferences = new(db, workflowDb);

    private sealed record Written(Automation Automation, AutomationHoldResponse[] Holds, IReadOnlyList<TriggerChange> Changes)
    {
        public static Written Untouched(Automation automation) => new(automation, HoldsOf(automation), []);
    }

    public async Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var automations = await db.Automations
            .AsNoTracking()
            .Include(a => a.Triggers)
            .Include(a => a.Holds)
            .AsSingleQuery()
            .Where(a => a.CreatedByUserId == userId)
            .OrderBy(a => a.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var missing = await MissingReferenceReader.ForAutomationsAsync(db, workflowDb, automations, cancellationToken).ConfigureAwait(false);

        var workflowNames = await WorkflowNamesAsync(
            automations.Select(a => a.WorkflowId), cancellationToken).ConfigureAwait(false);
        var automationIds = automations.Select(a => a.Id).ToArray();
        var findingCounts = await AutomationModelBlock.CountAsync(db, automationIds, cancellationToken).ConfigureAwait(false);
        var warningCounts = await AutomationModelBlock.CountWarningsAsync(db, automationIds, cancellationToken).ConfigureAwait(false);

        return automations.Select(a =>
        {
            var holds = HoldsOf(a);
            return new AutomationSummaryResponse(
                a.Id, a.Name, a.Description, a.FolderId, a.WorkflowId, NameOf(workflowNames, a.WorkflowId),
                AutomationRun.RunsNow(a), a.IsDebugMode, a.Triggers.Count, a.UpdatedAtUtc,
                a.Triggers.Count(t => ReferencesMissing(t, missing[a.Id])),
                a.TriggerMatchMode.ToString(), findingCounts.GetValueOrDefault(a.Id), HeldForDeviceModel(holds), holds.FirstOrDefault()?.Reason)
            {
                IsSwitchedOn = a.IsEnabled,
                Holds = holds,
                ModelWarningCount = warningCounts.GetValueOrDefault(a.Id),
                MissingReferenceCount = Places(missing[a.Id], ""),
                MissingInputCount = Places(missing[a.Id], "input:"),
                MissingBlockCount = Places(missing[a.Id], "workflow:"),
            };
        }).ToArray();
    }

    private static AutomationHoldResponse[] HoldsOf(Automation automation) => automation.Holds
        .OrderBy(hold => AutomationHoldSettlement.RankOf(hold.Reason))
        .Select(hold => new AutomationHoldResponse(hold.Reason, hold.Detail, hold.PlacedAtUtc))
        .ToArray();

    private static bool HeldForDeviceModel(IEnumerable<AutomationHoldResponse> holds) =>
        holds.Any(hold => hold.Reason == AutomationDisabledReasons.DeviceModel);

    private static int Places(IEnumerable<MissingReference> references, string prefix) =>
        references.Where(reference => reference.Location.StartsWith(prefix, StringComparison.Ordinal)).Select(reference => reference.Place).Distinct().Count();

    public async Task<AutomationResponse> GetAutomationAsync(Guid userId, Guid automationId, CancellationToken cancellationToken = default)
    {
        var automation = await ReadAsync(userId, automationId, cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationNotFoundException(automationId);
        return await AnswerAsync(automation, HoldsOf(automation), cancellationToken).ConfigureAwait(false);
    }

    private Task<Automation?> ReadAsync(Guid userId, Guid automationId, CancellationToken cancellationToken) =>
        db.Automations
            .AsNoTracking()
            .Include(a => a.Triggers)
            .Include(a => a.Holds)
            .AsSingleQuery()
            .FirstOrDefaultAsync(a => a.Id == automationId && a.CreatedByUserId == userId, cancellationToken);

    private Task<Automation?> LoadForWriteAsync(Guid userId, Guid automationId, CancellationToken cancellationToken) =>
        db.Automations
            .Include(a => a.Triggers)
            .Include(a => a.Holds)
            .AsSingleQuery()
            .FirstOrDefaultAsync(a => a.Id == automationId && a.CreatedByUserId == userId, cancellationToken);

    private async Task<AutomationResponse> AnswerAsync(Automation automation, AutomationHoldResponse[] holds,
        CancellationToken cancellationToken)
    {
        var findingCount = (await AutomationModelBlock.CountAsync(db, [automation.Id], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(automation.Id);
        var missing = (await MissingReferenceReader.ForAutomationsAsync(db, workflowDb, [automation], cancellationToken).ConfigureAwait(false))[automation.Id].ToArray();
        var warningCount = (await AutomationModelBlock.CountWarningsAsync(db, [automation.Id], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(automation.Id);
        return MapToResponse(automation, holds, await WorkflowNameAsync(automation.WorkflowId, cancellationToken).ConfigureAwait(false),
            missing, findingCount, warningCount);
    }

    public async Task<AutomationResponse> CreateAutomationAsync(Guid userId, CreateAutomationRequest request, CancellationToken cancellationToken = default)
    {
        var workflowExists = await workflowDb.Workflows.AsNoTracking().AnyAsync(w => w.Id == request.WorkflowId && w.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);
        if (!workflowExists)
            throw new WorkflowNotFoundException(request.WorkflowId);

        await ValidateFolderAsync(userId, request.FolderId, cancellationToken).ConfigureAwait(false);

        var matchMode = ParseMatchMode(request.TriggerMatchMode, nameof(request.TriggerMatchMode))
            ?? AutomationTriggerMatchMode.Any;
        EnsureTriggerSetIsSatisfiable(
            matchMode,
            (request.Triggers ?? []).Select(t => (t.TriggerTypeId, (string?)t.ConfigurationJson)),
            nameof(request.Triggers));

        var now = clock.UtcNow;
        var automation = new Automation(
            Guid.NewGuid(), request.Name, request.Description,
            request.WorkflowId, request.InputParametersJson, true, false, userId, now, request.FolderId,
            matchMode);

        var addedTriggers = new List<AutomationTrigger>();
        if (request.Triggers is { Count: > 0 })
        {
            foreach (var triggerReq in request.Triggers)
            {
                await ValidateTriggerAsync(triggerReq.TriggerTypeId, triggerReq.ConfigurationJson, cancellationToken).ConfigureAwait(false);
                await EnsureWebhookIdAvailableAsync(userId, triggerReq.TriggerTypeId, triggerReq.ConfigurationJson, null, cancellationToken).ConfigureAwait(false);
                var trigger = new AutomationTrigger(
                    Guid.NewGuid(), automation.Id, triggerReq.TriggerTypeId,
                    triggerConfigProtector.ProtectNew(triggerReq.TriggerTypeId, triggerReq.ConfigurationJson), true, now);
                db.AutomationTriggers.Add(trigger);
                addedTriggers.Add(trigger);
            }
        }

        db.Automations.Add(automation);
        var holds = Array.Empty<AutomationHoldResponse>();
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await findings.LockAsync(cancellationToken).ConfigureAwait(false);
            await TakeFolderAsync(userId, request.FolderId, cancellationToken).ConfigureAwait(false);
            automation.RewriteInputsForHost(
                await AdmitInputsAsync(automation.WorkflowId, request.InputParametersJson, cancellationToken).ConfigureAwait(false), now);
            await ClaimWebhookIdsAsync(userId,
                (request.Triggers ?? []).Select(t => (t.TriggerTypeId, (string?)t.ConfigurationJson, (Guid?)null)),
                cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            holds = (await SettleDerivedAsync(automation, now, cancellationToken).ConfigureAwait(false)).Holds;
            await NoteAsync(automation.Id, HasSunTrigger(addedTriggers), now, cancellationToken).ConfigureAwait(false);
            await audit.CreatedAsync(userId, automation, addedTriggers, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await AnswerAsync(automation, holds, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutomationResponse> UpdateAutomationAsync(Guid userId, Guid automationId, UpdateAutomationRequest request, CancellationToken cancellationToken = default)
    {
        var current = await ReadAsync(userId, automationId, cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationNotFoundException(automationId);
        var matchMode = ParseMatchMode(request.TriggerMatchMode, nameof(request.TriggerMatchMode));
        TriggerDraft triggers = request.Triggers is null ? new TriggerDraft.Keep() : new TriggerDraft.Replace(request.Triggers);

        var written = await ChangeAsync(userId, current, automation => new AutomationDraft(
                request.Name, request.Description, request.FolderId, request.WorkflowId, request.InputParametersJson,
                matchMode ?? automation.TriggerMatchMode, triggers),
            () => new AutomationNotFoundException(automationId), cancellationToken).ConfigureAwait(false);

        return await AnswerAsync(written.Automation, written.Holds, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutomationTriggerResponse> AddTriggerAsync(Guid userId, Guid automationId, CreateAutomationTriggerRequest request, CancellationToken cancellationToken = default)
    {
        var current = await ReadAsync(userId, automationId, cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationNotFoundException(automationId);
        var item = new UpdateAutomationTriggerItem(null, request.TriggerTypeId, request.ConfigurationJson);

        var written = await ChangeAsync(userId, current, automation => AutomationDraft.Of(automation, new TriggerDraft.Add(item)),
            () => new AutomationNotFoundException(automationId), cancellationToken).ConfigureAwait(false);

        var added = written.Changes.Single(change => change.Action == AutomationAuditTrail.TriggerAdded).TriggerId;
        return await TriggerAnswerAsync(written.Automation, added, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutomationTriggerResponse> UpdateTriggerAsync(Guid userId, Guid automationId, Guid triggerId, UpdateAutomationTriggerRequest request, CancellationToken cancellationToken = default)
    {
        var current = await ReadAsync(userId, automationId, cancellationToken).ConfigureAwait(false);
        if (current?.Triggers.Any(trigger => trigger.Id == triggerId) != true)
            throw new AutomationTriggerNotFoundException(triggerId);
        var item = new UpdateAutomationTriggerItem(triggerId, request.TriggerTypeId, request.ConfigurationJson);

        var written = await ChangeAsync(userId, current, automation => AutomationDraft.Of(automation, new TriggerDraft.Edit(item)),
            () => new AutomationTriggerNotFoundException(triggerId), cancellationToken).ConfigureAwait(false);

        return await TriggerAnswerAsync(written.Automation, triggerId, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTriggerAsync(Guid userId, Guid automationId, Guid triggerId, CancellationToken cancellationToken = default)
    {
        var current = await ReadAsync(userId, automationId, cancellationToken).ConfigureAwait(false);
        if (current?.Triggers.Any(trigger => trigger.Id == triggerId) != true)
            throw new AutomationTriggerNotFoundException(triggerId);

        await ChangeAsync(userId, current, automation => AutomationDraft.Of(automation, new TriggerDraft.Remove(triggerId)),
            () => new AutomationTriggerNotFoundException(triggerId), cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutomationTriggerResponse> TriggerAnswerAsync(Automation automation, Guid triggerId,
        CancellationToken cancellationToken)
    {
        var trigger = automation.Triggers.Single(candidate => candidate.Id == triggerId);
        return MapTriggerResponse(trigger, await MissingReferenceReader.ForTriggerAsync(db, trigger, cancellationToken).ConfigureAwait(false));
    }

    public async Task DeleteAutomationAsync(Guid userId, Guid automationId, CancellationToken cancellationToken = default)
    {
        await using var write = await AutomationRowWrite.BeginAsync(db, [automationId], cancellationToken,
            () => findings.LockAsync(cancellationToken)).ConfigureAwait(false);
        var automation = await db.Automations
            .Include(a => a.Holds)
            .FirstOrDefaultAsync(a => a.Id == automationId && a.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationNotFoundException(automationId);

        var now = clock.UtcNow;
        if (automation.Holds.Count > 0)
            events.Raise(db, new AutomationHoldsChanged([automationId], [], now));
        var hadSunTrigger = await HasStoredSunTriggerAsync(automationId, cancellationToken).ConfigureAwait(false);
        db.Automations.Remove(automation);
        events.Raise(db, new ObjectRemoved(HomeObjectKind.Automation, [automationId]));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await SunTriggerLocationAlert.NoteAsync(db, homeConfig, events, [automationId], hadSunTrigger, cancellationToken)
            .ConfigureAwait(false);
        await findings.SettleAsync([new FindingObject(AutomationObjectType, automationId)], [], now, cancellationToken)
            .ConfigureAwait(false);
        await audit.DeletedAsync(userId, automation, cancellationToken).ConfigureAwait(false);
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutomationResponse> SetEnabledAsync(Guid userId, Guid automationId, bool isEnabled, CancellationToken cancellationToken = default)
    {
        Automation automation;
        await using (var write = await AutomationRowWrite.BeginAsync(db, [automationId], cancellationToken).ConfigureAwait(false))
        {
            automation = await LoadForWriteAsync(userId, automationId, cancellationToken).ConfigureAwait(false)
                ?? throw new AutomationNotFoundException(automationId);
            if (automation.IsEnabled != isEnabled)
            {
                var now = clock.UtcNow;
                automation.SetEnabled(isEnabled, now);
                if (automation.Holds.Count > 0)
                    events.Raise(db, new AutomationHoldsChanged([automationId], [], now));
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await SunTriggerLocationAlert.NoteAsync(db, homeConfig, events, [automationId], HasSunTrigger(automation.Triggers),
                    cancellationToken).ConfigureAwait(false);
                await audit.EnabledChangedAsync(userId, automationId, isEnabled, cancellationToken).ConfigureAwait(false);
            }

            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await AnswerAsync(automation, HoldsOf(automation), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutomationResponse> SetDebugModeAsync(Guid userId, Guid automationId, bool isDebugMode, CancellationToken cancellationToken = default)
    {
        Automation automation;
        await using (var write = await AutomationRowWrite.BeginAsync(db, [automationId], cancellationToken).ConfigureAwait(false))
        {
            automation = await LoadForWriteAsync(userId, automationId, cancellationToken).ConfigureAwait(false)
                ?? throw new AutomationNotFoundException(automationId);
            if (automation.IsDebugMode != isDebugMode)
            {
                automation.SetDebugMode(isDebugMode, clock.UtcNow);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await AnswerAsync(automation, HoldsOf(automation), cancellationToken).ConfigureAwait(false);
    }

    private async Task<Written> ChangeAsync(Guid userId, Automation current, Func<Automation, AutomationDraft> propose,
        Func<Exception> gone, CancellationToken cancellationToken)
    {
        var draft = propose(current);
        var planned = draft.Against(current, Keeps);
        switch (planned)
        {
            case AutomationChange.Nothing:
                return Written.Untouched(current);
            case AutomationChange.Labels:
                await ValidateFolderAsync(userId, draft.FolderId, cancellationToken).ConfigureAwait(false);
                break;
            case AutomationChange.Behaviour:
                await CheckAsync(userId, current, draft, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException($"The automation change {planned} has no rule.");
        }

        var movesInto = draft.Triggers.SavesTheAutomation ? draft.FolderId : null;
        return await WriteAsync(userId, current.Id, movesInto, propose, planned, gone, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Written> WriteAsync(Guid userId, Guid automationId, Guid? movesInto, Func<Automation, AutomationDraft> propose,
        AutomationChange planned, Func<Exception> gone, CancellationToken cancellationToken)
    {
        var behaves = planned == AutomationChange.Behaviour;
        await using var write = await AutomationRowWrite.BeginAsync(db, [automationId], cancellationToken, async () =>
        {
            if (behaves) await findings.LockAsync(cancellationToken).ConfigureAwait(false);
            await TakeFolderAsync(userId, movesInto, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        var automation = await LoadForWriteAsync(userId, automationId, cancellationToken).ConfigureAwait(false) ?? throw gone();
        var draft = propose(automation);
        if (behaves && draft.Triggers.SavesTheAutomation)
            draft = draft with
            {
                InputParametersJson = await AdmitInputsAsync(draft.WorkflowId, draft.InputParametersJson, cancellationToken).ConfigureAwait(false),
            };
        var change = behaves ? draft.Against(automation, Keeps) : draft.LabelsAgainst(automation);
        var written = change switch
        {
            AutomationChange.Nothing => Written.Untouched(automation),
            AutomationChange.Labels => await RelabelAsync(userId, automation, draft, cancellationToken).ConfigureAwait(false),
            AutomationChange.Behaviour => await RebuildAsync(userId, automation, draft, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"The automation change {change} has no rule."),
        };
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        return written;
    }

    private async Task<Written> RelabelAsync(Guid userId, Automation automation, AutomationDraft draft, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var previousName = automation.Name;
        automation.Update(draft.Name, draft.Description, automation.WorkflowId, automation.InputParametersJson, now, draft.FolderId);
        if (automation.Name != previousName && automation is { IsEnabled: true, Holds.Count: > 0 })
            events.Raise(db, new AutomationHoldsChanged([automation.Id], [], now));
        NoteRename(automation, previousName);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await audit.UpdatedAsync(userId, automation, [], cancellationToken).ConfigureAwait(false);
        return Written.Untouched(automation);
    }

    private async Task<Written> RebuildAsync(Guid userId, Automation automation, AutomationDraft draft, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var previousName = automation.Name;
        var hadSunTrigger = HasSunTrigger(automation.Triggers);
        if (draft.ForgetsInputsBaseline(automation))
            await db.AutomationHolds
                .Where(hold => hold.AutomationId == automation.Id && hold.Reason == AutomationDisabledReasons.WorkflowInputsChanged)
                .ExecuteUpdateAsync(setters => setters.SetProperty(hold => hold.InputsBaselineJson, (string?)null), cancellationToken)
                .ConfigureAwait(false);
        var changes = await ApplyTriggersAsync(userId, automation, draft.Triggers, now, cancellationToken).ConfigureAwait(false);
        Stamp(automation, draft, now);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var (holds, settled) = await SettleDerivedAsync(automation, now, cancellationToken).ConfigureAwait(false);
        NoteRename(automation, previousName);
        await NoteAsync(automation.Id, hadSunTrigger || HasSunTrigger(automation.Triggers), now, cancellationToken)
            .ConfigureAwait(false);
        if (automation.Name != previousName && automation.IsEnabled && holds.Length > 0 && !settled)
        {
            events.Raise(db, new AutomationHoldsChanged([automation.Id], [], now));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await AuditAsync(userId, automation, draft.Triggers, changes, cancellationToken).ConfigureAwait(false);
        return new Written(automation, holds, changes);
    }

    private void NoteRename(Automation automation, string previousName)
    {
        if (automation.Name != previousName)
        {
            events.Raise(db, new ObjectRenamed(HomeObjectKind.Automation, automation.Id));
        }
    }

    private async Task NoteAsync(Guid automationId, bool hasSunTrigger, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await MissingReferenceNotes.NoteAsync(db, workflowDb, events, HomeObjectKind.Automation, [automationId], now, cancellationToken)
            .ConfigureAwait(false);
        await SunTriggerLocationAlert.NoteAsync(db, homeConfig, events, [automationId], hasSunTrigger, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool HasSunTrigger(IEnumerable<AutomationTrigger> triggers) =>
        triggers.Any(trigger => SunTriggerLocationAlert.IsSun(trigger.TriggerTypeId));

    private async Task<bool> HasStoredSunTriggerAsync(Guid automationId, CancellationToken cancellationToken) =>
        HasSunTrigger(await db.AutomationTriggers.AsNoTracking().Where(trigger => trigger.AutomationId == automationId)
            .ToListAsync(cancellationToken).ConfigureAwait(false));

    private static void Stamp(Automation automation, AutomationDraft draft, DateTimeOffset now)
    {
        switch (draft.Triggers)
        {
            case TriggerDraft.Keep or TriggerDraft.Replace:
                automation.Update(draft.Name, draft.Description, draft.WorkflowId, draft.InputParametersJson, now, draft.FolderId,
                    draft.MatchMode);
                break;
            case TriggerDraft.Edit:
                automation.NoteRunChange(now);
                break;
            case TriggerDraft.Add or TriggerDraft.Remove:
                break;
            default:
                throw new InvalidOperationException($"The trigger change {draft.Triggers.GetType().Name} has no rule for the automation.");
        }
    }

    private async Task AuditAsync(Guid userId, Automation automation, TriggerDraft triggers, IReadOnlyList<TriggerChange> changes,
        CancellationToken cancellationToken)
    {
        if (triggers.SavesTheAutomation)
        {
            await audit.UpdatedAsync(userId, automation, changes, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var change in changes)
            await audit.TriggerAsync(userId, change.Action, automation.Id, change.TriggerId, change.TriggerTypeId, cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<(AutomationHoldResponse[] Holds, bool Announced)> SettleDerivedAsync(Automation automation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        DeviceReference[] references =
        [
            .. AutomationTriggerReferenceSource.Read(automation.Triggers, null),
            .. await inputReferences.ReadForAsync(automation, cancellationToken).ConfigureAwait(false),
        ];
        await findings.SettleAsync([new FindingObject(AutomationObjectType, automation.Id)], references, now, cancellationToken)
            .ConfigureAwait(false);
        var settlement = await AutomationHoldSettlement
            .SettleDetailedAsync(db, events, [automation.Id], HoldSettling.PlaceAndLift, now, cancellationToken).ConfigureAwait(false);
        return (HoldsAfter(automation, settlement, now), settlement.Changes.Count > 0);
    }

    private static AutomationHoldResponse[] HoldsAfter(Automation loaded, AutomationHoldSettlement.Settlement settlement, DateTimeOffset now)
    {
        var plan = settlement.Plans.SingleOrDefault(candidate => candidate.Automation.Id == loaded.Id);
        if (plan is null) return HoldsOf(loaded);
        var placedAt = plan.Automation.Holds.ToDictionary(hold => hold.Reason, hold => hold.PlacedAtUtc);
        return plan.HoldsAfter()
            .Select(fact => new AutomationHoldResponse(fact.Reason, fact.Detail, placedAt.TryGetValue(fact.Reason, out var at) ? at : now))
            .ToArray();
    }

    private async Task TakeFolderAsync(Guid userId, Guid? folderId, CancellationToken cancellationToken)
    {
        if (folderId is { } folder)
            await AutomationFolderLock.TakeForMoveInAsync(db, userId, folder, cancellationToken).ConfigureAwait(false);
    }

    private bool Keeps(AutomationTrigger trigger, UpdateAutomationTriggerItem item) =>
        string.Equals(trigger.TriggerTypeId, item.TriggerTypeId, StringComparison.Ordinal)
        && AutomationDraft.SameJson(
            StripSensitiveTriggerMask(item.TriggerTypeId, item.ConfigurationJson, trigger.ConfigurationJson), trigger.ConfigurationJson);

    private string ResolvedConfiguration(AutomationTrigger? current, UpdateAutomationTriggerItem item) =>
        current is null
            ? RejectUnresolvedSensitiveMask(item.TriggerTypeId, item.ConfigurationJson)
            : StripSensitiveTriggerMask(item.TriggerTypeId, item.ConfigurationJson, current.ConfigurationJson);

    private async Task CheckAsync(Guid userId, Automation current, AutomationDraft draft, CancellationToken cancellationToken)
    {
        if (draft.Triggers.SavesTheAutomation)
        {
            var workflowExists = await workflowDb.Workflows.AsNoTracking()
                .AnyAsync(w => w.Id == draft.WorkflowId && w.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);
            if (!workflowExists)
                throw new WorkflowNotFoundException(draft.WorkflowId);
            await ValidateFolderAsync(userId, draft.FolderId, cancellationToken).ConfigureAwait(false);
        }

        if (draft.Triggers.SatisfiabilitySet(current) is { } satisfiability)
            EnsureTriggerSetIsSatisfiable(draft.MatchMode, satisfiability,
                draft.Triggers.SavesTheAutomation ? nameof(UpdateAutomationRequest.Triggers) : nameof(CreateAutomationTriggerRequest.ConfigurationJson));

        var existing = current.Triggers.ToDictionary(trigger => trigger.Id);
        var listed = draft.Triggers.Listed();
        RefuseInvalidClaims(existing, listed);
        foreach (var item in listed)
        {
            var configurationJson = ResolvedConfiguration(item.Id is { } id ? existing[id] : null, item);
            await ValidateTriggerAsync(item.TriggerTypeId, configurationJson, cancellationToken).ConfigureAwait(false);
            await EnsureWebhookIdAvailableAsync(userId, item.TriggerTypeId, configurationJson, item.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(Guid userId, Guid automationId, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default)
    {
        var paged = await GetExecutionsPagedAsync(userId, automationId, skip: 0, take: 100, hasErrors, status, cancellationToken).ConfigureAwait(false);
        return paged.Items;
    }

    public async Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(
        Guid userId, Guid automationId, int skip = 0, int take = 50,
        bool? hasErrors = null, string? status = null,
        CancellationToken cancellationToken = default)
    {
        var automationExists = await db.Automations.AnyAsync(a => a.Id == automationId && a.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);
        if (!automationExists)
            throw new AutomationNotFoundException(automationId);

        (skip, take) = Paging.ClampSkipTake(skip, take, 200);

        var query = BuildExecutionsQuery(workflowDb, automationId, hasErrors, status);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        var executions = await query
            .OrderByDescending(e => e.StartedAtUtc)
            .ApplySkipTake(skip, take, 200)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedWorkflowExecutionsResponse(
            executions.Select(MapExecutionResponse).ToArray(),
            totalCount,
            skip,
            take);
    }

    private static IQueryable<WorkflowExecutionLog> BuildExecutionsQuery(
        WorkflowDbContext context, Guid automationId, bool? hasErrors, string? status)
    {
        var query = context.WorkflowExecutionLogs
            .AsNoTracking()
            .Where(e => e.AutomationId == automationId);

        if (hasErrors == true)
        {
            query = query.Where(e => e.FailureReason != null
                || context.WorkflowExecutionSteps.Any(s => s.ExecutionLogId == e.Id && s.ErrorJson != null));
        }

        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<WorkflowExecutionStatus>(status, ignoreCase: true, out var parsed))
        {
            query = query.Where(e => e.Status == parsed);
        }

        return query;
    }

    public async Task<WorkflowExecutionDetailResponse> GetExecutionAsync(Guid userId, Guid automationId, Guid executionId, CancellationToken cancellationToken = default)
    {
        var execution = await workflowDb.WorkflowExecutionLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == executionId && e.AutomationId == automationId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowExecutionNotFoundException(executionId);

        var automationExists = await db.Automations.AnyAsync(a => a.Id == automationId && a.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);
        if (!automationExists)
            throw new AutomationNotFoundException(automationId);

        var entries = await workflowDb.WorkflowExecutionLogEntries
            .AsNoTracking()
            .Where(entry => entry.ExecutionLogId == executionId)
            .OrderBy(entry => entry.Timestamp)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var steps = await workflowDb.WorkflowExecutionSteps
            .AsNoTracking()
            .Where(s => s.ExecutionLogId == executionId)
            .OrderBy(s => s.SortOrder)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var durationMs = execution.CompletedAtUtc.HasValue
            ? (execution.CompletedAtUtc.Value - execution.StartedAtUtc).TotalMilliseconds
            : (double?)null;

        var machineRun = await machineRuns.ListAsync(
            new MachineRunQuery { ExecutionIds = [executionId], PageSize = 1 }, cancellationToken).ConfigureAwait(false);

        return new WorkflowExecutionDetailResponse(
            execution.Id, execution.AutomationId, execution.WorkflowId,
            execution.TriggerId, execution.Status.ToString(),
            execution.StartedAtUtc, execution.CompletedAtUtc,
            execution.ErrorMessage, durationMs,
            entries.Select(e => new WorkflowExecutionLogEntryResponse(
                e.Id, e.NodeId, e.BlockTypeId, e.Level.ToString(),
                e.Message, e.DataJson, e.IterationIndex, e.CallStackJson, e.Timestamp)
            {
                AttemptNumber = e.AttemptNumber,
            }).ToArray(),
            steps.Select(s => new WorkflowExecutionStepResponse(
                s.Id, s.NodeId, s.NodeType, s.StartedAt, s.EndedAt,
                s.DurationMs, s.Status.ToString(), s.SortOrder,
                s.InputsJson, s.OutputsJson, s.ErrorMessage, s.ErrorStackTrace, s.ErrorJson)
            {
                AttemptNumber = s.AttemptNumber,
                CallStackJson = s.CallStackJson,
            }).ToArray(),
            execution.OutputsJson)
        {
            FailureReason = execution.FailureReason,
            GrantedAtUtc = machineRun.Rows.SingleOrDefault()?.GrantedAt,
        };
    }

    private async Task<List<TriggerChange>> ApplyTriggersAsync(
        Guid userId,
        Automation automation,
        TriggerDraft triggers,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = automation.Triggers.ToDictionary(trigger => trigger.Id);
        var listed = triggers.Listed();
        RefuseInvalidClaims(existing, listed);
        var droppedIds = triggers.Dropped(automation);
        var resolved = listed
            .Select(item => (Item: item, Current: item.Id is { } id ? existing[id] : null))
            .Select(pair => (pair.Item, pair.Current, Configuration: ResolvedConfiguration(pair.Current, pair.Item)))
            .ToArray();
        await ClaimWebhookIdsAsync(userId,
            resolved.Select(entry => (entry.Item.TriggerTypeId, (string?)entry.Configuration, entry.Item.Id)), cancellationToken)
            .ConfigureAwait(false);

        var changes = new List<TriggerChange>();
        foreach (var (item, current, configurationJson) in resolved)
        {
            if (current is null)
                changes.Add(AddTrigger(automation.Id, item.TriggerTypeId, configurationJson, now));
            else if (EditTrigger(current, item.TriggerTypeId, configurationJson) is { } edited)
                changes.Add(edited);
        }

        foreach (var droppedId in droppedIds)
        {
            var dropped = existing.GetValueOrDefault(droppedId) ?? throw new AutomationTriggerNotFoundException(droppedId);
            db.AutomationTriggers.Remove(dropped);
            changes.Add(new TriggerChange(AutomationAuditTrail.TriggerRemoved, dropped.Id, dropped.TriggerTypeId));
        }

        return changes;
    }

    private TriggerChange AddTrigger(Guid automationId, string triggerTypeId, string configurationJson, DateTimeOffset now)
    {
        var added = new AutomationTrigger(Guid.NewGuid(), automationId, triggerTypeId,
            triggerConfigProtector.ProtectNew(triggerTypeId, configurationJson), true, now);
        db.AutomationTriggers.Add(added);
        return new TriggerChange(AutomationAuditTrail.TriggerAdded, added.Id, added.TriggerTypeId);
    }

    private TriggerChange? EditTrigger(AutomationTrigger current, string triggerTypeId, string configurationJson)
    {
        var protectedJson = triggerConfigProtector.ProtectEdited(current.Id, triggerTypeId, configurationJson, current.ConfigurationJson);
        if (current.TriggerTypeId == triggerTypeId && AutomationDraft.SameJson(current.ConfigurationJson, protectedJson))
            return null;

        current.Update(triggerTypeId, protectedJson);
        return new TriggerChange(AutomationAuditTrail.TriggerUpdated, current.Id, current.TriggerTypeId);
    }

    private static void RefuseInvalidClaims(
        Dictionary<Guid, AutomationTrigger> existing,
        IReadOnlyCollection<UpdateAutomationTriggerItem> incoming)
    {
        var claimedIds = incoming.Where(item => item.Id.HasValue).Select(item => item.Id!.Value).ToArray();
        if (claimedIds.Distinct().Count() != claimedIds.Length)
        {
            throw new ArgumentException("The same trigger is listed more than once.", nameof(incoming));
        }

        foreach (var claimedId in claimedIds)
        {
            if (!existing.ContainsKey(claimedId)) throw new AutomationTriggerNotFoundException(claimedId);
        }
    }

    private string RejectUnresolvedSensitiveMask(string triggerTypeId, string configurationJson)
    {
        if (TryParseObject(configurationJson) is not { } incoming) return configurationJson;

        RefuseMixedMask(SensitiveTriggerFieldNames(triggerTypeId), incoming);
        var unresolved = SensitiveTriggerFieldNames(triggerTypeId)
            .Where(name => incoming[name] is JsonValue value
                           && value.TryGetValue<string>(out var text)
                           && string.Equals(text, SensitiveMaskSentinel, StringComparison.Ordinal))
            .ToArray();
        return unresolved.Length == 0
            ? configurationJson
            : throw new ArgumentException(
                $"A new trigger cannot keep a hidden value — re-enter: {string.Join(", ", unresolved)}.",
                nameof(configurationJson));
    }

    private static AutomationTriggerMatchMode? ParseMatchMode(string? raw, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Enum.TryParse<AutomationTriggerMatchMode>(raw.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : throw new ArgumentException(
                $"Trigger match mode '{raw}' is not recognised. Use "
                + $"'{nameof(AutomationTriggerMatchMode.Any)}' or '{nameof(AutomationTriggerMatchMode.All)}'.",
                parameterName);
    }

    private void EnsureTriggerSetIsSatisfiable(
        AutomationTriggerMatchMode matchMode,
        IEnumerable<(string TriggerTypeId, string? ConfigurationJson)> triggers,
        string parameterName)
    {
        if (TriggerSetSatisfiability.DescribeRefusal(stateConditions, matchMode, triggers) is { } refusal)
        {
            throw new ArgumentException(refusal, parameterName);
        }
    }

    private async Task ValidateFolderAsync(Guid userId, Guid? folderId, CancellationToken cancellationToken)
    {
        if (folderId.HasValue)
        {
            var folderExists = await db.AutomationFolders
                .AnyAsync(f => f.Id == folderId.Value && f.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);
            if (!folderExists)
                throw new AutomationFolderNotFoundException(folderId.Value);
        }
    }

    private static readonly Reeve.EntityFrameworkCore.AdvisoryLocks.AdvisoryLockKey WebhookIdClaimsKey =
        Reeve.EntityFrameworkCore.AdvisoryLocks.AdvisoryLockKey.FromHashedText("automation-webhook-id-claims");

    private static bool IsWebhook(string triggerTypeId) =>
        string.Equals(triggerTypeId, WebhookTriggerTypeId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The availability check is a read, so two users saving the same id at once would both pass it. Inside the write's
    /// transaction this takes one cluster-wide lock for webhook claims and checks again: the second claimer waits for the
    /// first to commit and then sees its trigger. Claims are rare, so one lock for all ids costs nothing.
    /// </summary>
    private async Task ClaimWebhookIdsAsync(
        Guid userId,
        IEnumerable<(string TriggerTypeId, string? ConfigurationJson, Guid? ExcludingTriggerId)> triggers,
        CancellationToken cancellationToken)
    {
        var webhooks = triggers.Where(t => IsWebhook(t.TriggerTypeId)).ToArray();
        if (webhooks.Length == 0)
            return;

        await db.Database.AdvisoryXactLockAsync(WebhookIdClaimsKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var (typeId, configurationJson, excluding) in webhooks)
            await EnsureWebhookIdAvailableAsync(userId, typeId, configurationJson, excluding, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureWebhookIdAvailableAsync(Guid userId, string triggerTypeId, string? configurationJson, Guid? excludingTriggerId, CancellationToken cancellationToken)
    {
        if (!string.Equals(triggerTypeId, WebhookTriggerTypeId, StringComparison.OrdinalIgnoreCase))
            return;

        var webhookId = ExtractWebhookIdFromConfig(configurationJson)
            ?? throw new ArgumentException("A webhook identifier must be text in quotation marks.", nameof(configurationJson));

        if (webhookId != webhookId.Trim())
            throw new ArgumentException("A webhook identifier cannot start or end with whitespace.", nameof(configurationJson));

        var otherUsersWebhookConfigs = await db.AutomationTriggers
            .Where(t => t.TriggerTypeId == WebhookTriggerTypeId
                        && t.Automation.CreatedByUserId != userId
                        && (excludingTriggerId == null || t.Id != excludingTriggerId))
            .Select(t => t.ConfigurationJson)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (otherUsersWebhookConfigs.Any(cfg => string.Equals(ExtractWebhookIdFromConfig(cfg), webhookId, StringComparison.Ordinal)))
            throw new ArgumentException("This webhook identifier is already in use.");

        await ForgetUnownedWebhookHistoryAsync(webhookId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ForgetUnownedWebhookHistoryAsync(string webhookId, CancellationToken cancellationToken)
    {
        var heldConfigs = await db.AutomationTriggers
            .Where(t => t.TriggerTypeId == WebhookTriggerTypeId)
            .Select(t => t.ConfigurationJson)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (heldConfigs.Any(cfg => string.Equals(ExtractWebhookIdFromConfig(cfg), webhookId, StringComparison.Ordinal)))
            return;

        await db.WebhookInvocations
            .Where(x => x.WebhookId == webhookId)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? ExtractWebhookIdFromConfig(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(configurationJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("webhookId", out var el)
                   && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task ValidateTriggerAsync(string triggerTypeId, string? configurationJson, CancellationToken cancellationToken)
    {
        var type = BuiltInTriggerTypeCatalogue.Find(triggerTypeId)
            ?? throw new InvalidTriggerTypeException(triggerTypeId);

        Dictionary<string, JsonElement>? config;
        try
        {
            config = TriggerConfigJson.Parse(configurationJson);
        }
        catch (JsonException)
        {
            throw new ArgumentException(
                "Trigger configuration is not a valid JSON object.", nameof(configurationJson));
        }

        var missing = type.ConfigurationSchema
            .Where(field => field.Required && string.IsNullOrEmpty(field.DefaultValue))
            .Select(field => field.Name)
            .Where(name => !TriggerConfigJson.IsPresent(config, name))
            .ToArray();
        if (missing.Length > 0)
        {
            throw new ArgumentException(
                $"Trigger '{triggerTypeId}' is missing required configuration: {string.Join(", ", missing)}.",
                nameof(configurationJson));
        }

        var referenced = type.ConfigurationSchema
            .Where(field => field.Sensitive)
            .Select(field => field.Name)
            .Where(name => SecretReferenceParser.IsReference(TriggerConfigJson.Text(config, name)))
            .ToArray();
        if (referenced.Length > 0)
        {
            throw new ArgumentException(
                $"Trigger '{triggerTypeId}' takes a typed secret only, not a secret provider reference: {string.Join(", ", referenced)}.",
                nameof(configurationJson));
        }

        if (string.Equals(triggerTypeId, "CameraPlateRecognized", StringComparison.OrdinalIgnoreCase))
        {
            ValidateWatchedPlates(config, nameof(configurationJson));
        }

        if (string.Equals(triggerTypeId, "StateChange", StringComparison.OrdinalIgnoreCase))
        {
            await ValidateStateChangeTriggerAsync(config, nameof(configurationJson), cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(triggerTypeId, "CameraMotion", StringComparison.OrdinalIgnoreCase)
            && TriggerConfigJson.Text(config, "edge") is { } edge
            && !string.IsNullOrWhiteSpace(edge)
            && !CameraMotionEdge.IsStarted(edge)
            && !CameraMotionEdge.IsStopped(edge))
        {
            throw new ArgumentException(
                "Trigger 'CameraMotion' has an unknown edge; use 'started' or 'stopped'.",
                nameof(configurationJson));
        }

        if (DeviceBoundTriggerTypeIds.FirstOrDefault(
                id => string.Equals(triggerTypeId, id, StringComparison.OrdinalIgnoreCase)) is { } deviceBound)
        {
            await ResolveTriggerDeviceAsync(config, deviceBound, nameof(configurationJson), cancellationToken)
                .ConfigureAwait(false);
        }

        ValidateCronExpression(triggerTypeId, config, nameof(configurationJson));
    }

    private async Task ValidateStateChangeTriggerAsync(
        Dictionary<string, JsonElement>? config, string parameterName, CancellationToken cancellationToken)
    {
        var hasDevice = TriggerConfigJson.IsPresent(config, "deviceId");
        var hasHelper = TriggerConfigJson.IsPresent(config, "helperId");
        if (hasDevice == hasHelper)
        {
            throw new ArgumentException(
                "Trigger 'StateChange' requires exactly one of 'deviceId' or 'helperId'.",
                parameterName);
        }

        if (hasDevice && !TriggerConfigJson.IsPresent(config, "canonicalCapabilityKey"))
        {
            throw new ArgumentException(
                "Trigger 'StateChange' on a device requires 'canonicalCapabilityKey'.",
                parameterName);
        }

        if (StateChangeComparison.DescribeConfigurationRefusal(config) is { } refusal)
        {
            throw new ArgumentException(refusal, parameterName);
        }

        if (hasDevice)
        {
            await ValidateCanonicalCapabilityKeyResolvesAsync(config!, parameterName, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateCronExpression(string triggerTypeId, Dictionary<string, JsonElement>? config, string parameterName)
    {
        if (string.Equals(triggerTypeId, "Cron", StringComparison.OrdinalIgnoreCase)
            && TriggerConfigJson.Text(config, "cronExpression") is { } cron
            && !string.IsNullOrWhiteSpace(cron))
        {
            try
            {
                CronExpression.Parse(cron);
            }
            catch (CronFormatException exception)
            {
                throw new ArgumentException(
                    $"Trigger 'Cron' has an invalid cron expression: {exception.Message}", parameterName);
            }
        }
    }

    private async Task ValidateCanonicalCapabilityKeyResolvesAsync(
        Dictionary<string, JsonElement> config,
        string parameterName,
        CancellationToken cancellationToken)
    {
        var capabilityKey = TriggerConfigJson.Text(config, "canonicalCapabilityKey");
        if (string.IsNullOrWhiteSpace(capabilityKey))
        {
            return;
        }

        var device = await ResolveTriggerDeviceAsync(config, "StateChange", parameterName, cancellationToken)
            .ConfigureAwait(false);
        if (device is null)
        {
            return;
        }

        var descriptor = DeviceDescriptors.Of(device);

        if (capabilityKey.Contains(".channels[", StringComparison.Ordinal))
        {
            ValidateChannelCapabilityKey(capabilityKey, device, descriptor, parameterName);
            return;
        }

        if (CanonicalDeviceState.IsWriteOnly(capabilityKey))
        {
            throw new ArgumentException(
                $"Trigger 'StateChange' capability key '{capabilityKey}' is a write-only command that reports no state, so the automation would never fire.",
                parameterName);
        }

        if (!CanonicalDeviceStateReader.TryRead(device, out var state)) return;
        if (!CanonicalDeviceStateMap.Build(state, descriptor).ContainsKey(capabilityKey))
        {
            throw new ArgumentException(
                $"Trigger 'StateChange' capability key '{capabilityKey}' is not part of this device's canonical state — it would never resolve, so the automation would never fire. Momentary events such as button presses carry no state; observe those with the 'DeviceEvent' trigger.",
                parameterName);
        }
    }

    private static void ValidateChannelCapabilityKey(
        string capabilityKey, LogicalDevice device, CapabilityAvailabilityDescriptor? descriptor, string parameterName)
    {
        if (!ChannelMemberKeys.TryParse(capabilityKey, out var channelRoot, out var channelNumber, out var channelMember))
        {
            throw InvalidCanonicalChannelKey(capabilityKey, parameterName);
        }

        var channelsKey = ChannelMemberKeys.ListKey(channelRoot);
        if (descriptor is null
            || !Enum.TryParse<CanonicalDeviceType>(device.DeviceType, ignoreCase: true, out var deviceType)
            || descriptor.DeviceType != deviceType
            || CanonicalChannelMembers.For(deviceType).Count == 0
            || !CanonicalCapabilityCatalog.All.TryGetValue(deviceType, out var supportedCapabilities)
            || !supportedCapabilities.Any(capability =>
                capability.Kind == CapabilityKind.Channel
                && string.Equals(capability.Key, channelsKey, StringComparison.Ordinal)))
        {
            throw InvalidCanonicalChannelKey(capabilityKey, parameterName);
        }

        var declaration = descriptor.Capabilities.FirstOrDefault(capability =>
            capability.Kind == CapabilityKind.Channel
            && string.Equals(capability.Key, channelsKey, StringComparison.Ordinal));
        if (declaration is null
            || DeclaredChannelNumbersHelper.GetDeclaredNumbers(declaration)?.Contains(channelNumber) != true
            || !ChannelMemberDeclarations.IsDeclared(declaration, channelNumber, channelMember))
        {
            throw InvalidCanonicalChannelKey(capabilityKey, parameterName);
        }
    }

    private static ArgumentException InvalidCanonicalChannelKey(string capabilityKey, string parameterName) =>
        new($"Trigger 'StateChange' capability key '{capabilityKey}' is not part of this device's canonical state — it would never resolve, so the automation would never fire. Momentary events such as button presses carry no state; observe those with the 'DeviceEvent' trigger.",
            parameterName);

    private static readonly string[] DeviceBoundTriggerTypeIds =
        ["DeviceEvent", "CameraObjectDetected", "CameraPlateRecognized", "CameraSoundDetected", "CameraMotion"];

    private async Task<LogicalDevice?> ResolveTriggerDeviceAsync(
        Dictionary<string, JsonElement>? config,
        string triggerTypeId,
        string parameterName,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(TriggerConfigJson.Text(config, "deviceId"), out var deviceId))
        {
            return null;
        }

        var device = await db.LogicalDevices
            .AsNoTracking()
            .Include(entity => entity.Sources)
            .ThenInclude(source => source.CurrentState)
            .FirstOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null)
        {
            throw new ArgumentException(
                $"Trigger '{triggerTypeId}' references device '{deviceId}', which does not exist.",
                parameterName);
        }

        return device;
    }

    private static void ValidateWatchedPlates(Dictionary<string, JsonElement>? config, string parameterName)
    {
        if (config is null
            || !config.TryGetValue("plates", out var raw)
            || raw.ValueKind != JsonValueKind.String
            || string.Equals(
                config.GetValueOrDefault("matchMode").ValueKind == JsonValueKind.String
                    ? config["matchMode"].GetString()
                    : null,
                "any",
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var plates = PlateList.Lines(raw.GetString());
        if (plates.Count > PlateList.MaxPlates)
        {
            throw new ArgumentException(
                $"Trigger 'CameraPlateRecognized' watches at most {PlateList.MaxPlates} plates; this list has {plates.Count}.",
                parameterName);
        }

        foreach (var plate in plates)
        {
            if (plate.Length > PlateList.MaxPlateLength)
            {
                throw new ArgumentException(
                    $"Trigger 'CameraPlateRecognized' plate '{plate}' is longer than {PlateList.MaxPlateLength} characters.",
                    parameterName);
            }

            if (!PlateList.AllowedCharacters.IsMatch(plate))
            {
                throw new ArgumentException(
                    $"Trigger 'CameraPlateRecognized' plate '{plate}' may use letters, digits, spaces and hyphens only.",
                    parameterName);
            }
        }
    }

    private async Task<string?> AdmitInputsAsync(Guid workflowId, string? inputParametersJson, CancellationToken cancellationToken)
    {
        var published = await PublishedWorkflowInputsAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var refusals = await PropertyBindingCheck.JudgeAsync(published, inputParametersJson, new PropertyTargetDeviceTypes(db), cancellationToken)
            .ConfigureAwait(false);
        if (refusals.Count > 0)
            throw new AutomationInputBindingRefusedException(refusals[0].Parameter, refusals[0].Refusal.Code, refusals[0].Refusal.Message);
        return DeclaredWorkflowInputs.Keep(published, inputParametersJson);
    }

#pragma warning disable CS8602 // The navigation is null-checked in the projection, which EF translates as written.
    private Task<string?> PublishedWorkflowInputsAsync(Guid workflowId, CancellationToken cancellationToken) =>
        workflowDb.Workflows.AsNoTracking().Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion != null ? w.CurrentVersion.InputParametersJson ?? "[]" : null)
            .FirstOrDefaultAsync(cancellationToken);
#pragma warning restore CS8602

    private AutomationResponse MapToResponse(Automation a, AutomationHoldResponse[] holds, string workflowName,
        IReadOnlyList<MissingReference> missing, int findingCount, int warningCount)
    {
        var first = holds.FirstOrDefault();
        return new AutomationResponse(
            a.Id, a.Name, a.Description, a.FolderId, a.WorkflowId, workflowName,
            a.IsEnabled && holds.Length == 0, a.IsDebugMode, a.CreatedByUserId,
            a.CreatedAtUtc, a.UpdatedAtUtc,
            a.InputParametersJson,
            a.Triggers.Select(t => MapTriggerResponse(t, missing)).ToArray(),
            a.TriggerMatchMode.ToString(), findingCount, HeldForDeviceModel(holds), first?.Reason, false, first?.Detail)
        {
            IsSwitchedOn = a.IsEnabled,
            Holds = holds,
            ModelWarningCount = warningCount,
            MissingReferences = missing.Select(item => item.ToResponse()).ToArray(),
        };
    }

    private async Task<string> WorkflowNameAsync(Guid workflowId, CancellationToken cancellationToken) =>
        await workflowDb.Workflows.AsNoTracking()
            .Where(w => w.Id == workflowId)
            .Select(w => w.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? string.Empty;

    private async Task<Dictionary<Guid, string>> WorkflowNamesAsync(
        IEnumerable<Guid> workflowIds, CancellationToken cancellationToken)
    {
        var ids = workflowIds.Distinct().ToArray();
        return await workflowDb.Workflows.AsNoTracking()
            .Where(w => ids.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Name, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string NameOf(Dictionary<Guid, string> names, Guid workflowId) =>
        names.TryGetValue(workflowId, out var name) ? name : string.Empty;

    private AutomationTriggerResponse MapTriggerResponse(
        AutomationTrigger t, IEnumerable<MissingReference>? missing = null)
    {
        var type = BuiltInTriggerTypeCatalogue.Find(t.TriggerTypeId);
        return new AutomationTriggerResponse(
            t.Id, t.TriggerTypeId,
            type?.DisplayName ?? t.TriggerTypeId,
            MaskSensitiveTriggerConfig(t.TriggerTypeId, t.ConfigurationJson), t.IsEnabled, t.CreatedAtUtc,
            missing is not null && ReferencesMissing(t, missing));
    }

    private static bool ReferencesMissing(AutomationTrigger trigger, IEnumerable<MissingReference> missing)
        => missing.Any(item => item.Location == $"trigger:{trigger.Id}");

    private const string SensitiveMaskSentinel = Reeve.Application.Secrets.SecretMask.Value;

    private IReadOnlyCollection<string> SensitiveTriggerFieldNames(string triggerTypeId) =>
        triggerConfigProtector.SensitiveFieldNames(triggerTypeId);

    private string MaskSensitiveTriggerConfig(string triggerTypeId, string configurationJson)
    {
        var sensitive = SensitiveTriggerFieldNames(triggerTypeId);
        if (sensitive.Count == 0 || string.IsNullOrWhiteSpace(configurationJson) || TryParseObject(configurationJson) is not { } obj)
            return configurationJson;

        var masked = false;
        foreach (var name in sensitive)
        {
            if (obj[name] is JsonValue value && value.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
            {
                obj[name] = SensitiveMaskSentinel;
                masked = true;
            }
        }
        return masked ? obj.ToJsonString() : configurationJson;
    }

    private string StripSensitiveTriggerMask(string triggerTypeId, string incomingJson, string existingJson)
    {
        var sensitive = SensitiveTriggerFieldNames(triggerTypeId);
        if (sensitive.Count == 0 || string.IsNullOrWhiteSpace(incomingJson) || TryParseObject(incomingJson) is not { } incoming)
            return incomingJson;
        RefuseMixedMask(sensitive, incoming);
        var existing = TryParseObject(existingJson);

        var restored = false;
        foreach (var name in sensitive)
        {
            if (incoming[name] is not JsonValue value
                || !value.TryGetValue<string>(out var s)
                || !string.Equals(s, SensitiveMaskSentinel, StringComparison.Ordinal))
                continue;
            if (existing?[name] is JsonValue prior && prior.TryGetValue<string>(out var priorValue) && !string.IsNullOrEmpty(priorValue))
            {
                incoming[name] = priorValue;
                restored = true;
            }
        }
        return restored ? incoming.ToJsonString() : incomingJson;
    }

    private static void RefuseMixedMask(IReadOnlyCollection<string> sensitive, JsonObject incoming) =>
        Reeve.Application.Secrets.SecretMask.RefuseMixed(
            sensitive.Where(name => incoming[name] is JsonValue value && value.TryGetValue<string>(out _))
                .Select(name => KeyValuePair.Create(name, incoming[name]!.GetValue<string>())),
            sensitive);

    private static JsonObject? TryParseObject(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static WorkflowExecutionResponse MapExecutionResponse(WorkflowExecutionLog e)
    {
        var durationMs = e.CompletedAtUtc.HasValue
            ? (e.CompletedAtUtc.Value - e.StartedAtUtc).TotalMilliseconds
            : (double?)null;

        return new WorkflowExecutionResponse(
            e.Id, e.AutomationId, e.WorkflowId, e.TriggerId,
            e.Status.ToString(), e.StartedAtUtc, e.CompletedAtUtc,
            e.ErrorMessage, durationMs)
        {
            FailureReason = e.FailureReason,
        };
    }

}
