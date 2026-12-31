using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public static class AutomationHoldSettlement
{
    private static readonly string[] ReasonOrder =
    [
        AutomationDisabledReasons.DeviceRemoved,
        AutomationDisabledReasons.DeviceModel,
        AutomationDisabledReasons.WorkflowInputsChanged,
    ];

    internal abstract record HoldVerdict
    {
        internal sealed record Held(string? Detail, string? BaselineInputs = null) : HoldVerdict;

        internal sealed record Free : HoldVerdict;
    }

    internal sealed record InputsPublish(Guid WorkflowId, string? PreviousInputs);

    internal sealed record Settlement(IReadOnlyList<HoldPlan> Plans, IReadOnlyList<HoldChange> Changes);

    internal static int RankOf(string reason) => Array.IndexOf(ReasonOrder, reason);

    internal sealed record HoldPlacement(string Reason, string? Detail, string? BaselineInputs)
    {
        public AutomationHoldFact Fact => new(Reason, Detail);
    }

    internal sealed record HoldPlan(Automation Automation, IReadOnlyList<HoldPlacement> Place, IReadOnlyList<string> Lift)
    {
        public bool HasWork => Place.Count > 0 || Lift.Count > 0;

        public IReadOnlyList<AutomationHoldFact> HoldsAfter() => Automation.Holds
            .Select(hold => new AutomationHoldFact(hold.Reason, hold.Detail))
            .Where(hold => !Lift.Contains(hold.Reason) && Place.All(placed => placed.Reason != hold.Reason))
            .Concat(Place.Select(placed => placed.Fact))
            .OrderBy(hold => RankOf(hold.Reason))
            .ToArray();

        public AutomationHoldFact? NewHoldOf(string reason) =>
            Automation.Holds.Any(hold => hold.Reason == reason) ? null : Place.SingleOrDefault(hold => hold.Reason == reason)?.Fact;
    }

    internal static async Task<IReadOnlyList<HoldChange>> SettleLockingClosureAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, HoldSettling settling, DateTimeOffset now, CancellationToken cancellationToken,
        Func<Guid, string?>? nameOf = null) =>
        (await SettleLockedAsync(db, automationIds, settling, now, cancellationToken, nameOf, null).ConfigureAwait(false)).Changes;

    internal static async Task<IReadOnlyList<HoldChange>> SettleAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        HoldSettling settling, DateTimeOffset now, CancellationToken cancellationToken,
        WorkflowClosureLookup? closures = null, Func<Guid, string?>? nameOf = null) =>
        (await SettleRowsAsync(db, automationIds, settling, now, cancellationToken, closures, nameOf, null).ConfigureAwait(false)).Changes;

    internal static async Task<(IReadOnlyList<HoldChange> Changes, IReadOnlyList<DisabledAutomationInfo> Held)> PlaceWorkflowInputsAsync(
        ReeveDbContext db, Guid workflowId, string? previousInputs, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var automationIds = await db.Automations.AsNoTracking().Where(automation => automation.WorkflowId == workflowId)
            .Select(automation => automation.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var settlement = await SettleLockedAsync(db, automationIds, HoldSettling.PlaceOnly, now, cancellationToken, null,
            new InputsPublish(workflowId, previousInputs)).ConfigureAwait(false);
        var held = settlement.Plans
            .Where(plan => plan.Automation.IsEnabled)
            .Select(plan => plan.NewHoldOf(AutomationDisabledReasons.WorkflowInputsChanged) is { } hold
                ? new DisabledAutomationInfo(plan.Automation.Id, plan.Automation.Name, hold.Detail!)
                : null)
            .OfType<DisabledAutomationInfo>().ToArray();
        return (settlement.Changes, held);
    }

    private static async Task<Settlement> SettleLockedAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        HoldSettling settling, DateTimeOffset now, CancellationToken cancellationToken, Func<Guid, string?>? nameOf,
        InputsPublish? publish)
    {
        if (automationIds.Count == 0) return new Settlement([], []);
        var roots = await db.Automations.AsNoTracking().Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => automation.WorkflowId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        await using var write = await AutomationRowWrite.BeginAsync(db, automationIds, cancellationToken,
            () => DeviceModelAdvisoryLocks.AcquireClosureOfAsync(db, roots, cancellationToken)).ConfigureAwait(false);
        var settlement = await SettleRowsAsync(db, automationIds, settling, now, cancellationToken, null, nameOf, publish)
            .ConfigureAwait(false);
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        return settlement;
    }

    private static async Task<Settlement> SettleRowsAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        HoldSettling settling, DateTimeOffset now, CancellationToken cancellationToken,
        WorkflowClosureLookup? closures, Func<Guid, string?>? nameOf, InputsPublish? publish)
    {
        if (automationIds.Count == 0) return new Settlement([], []);
        await using var write = await AutomationRowWrite.BeginAsync(db, automationIds, cancellationToken).ConfigureAwait(false);
        var runningBefore = await RunningAsync(db, automationIds, cancellationToken).ConfigureAwait(false);
        var plans = (await PlanAsync(db, automationIds, settling, cancellationToken, closures, nameOf, publish).ConfigureAwait(false))
            .Where(plan => plan.HasWork).ToArray();
        foreach (var plan in plans)
            await WriteAsync(db, plan, now, cancellationToken).ConfigureAwait(false);
        var runningAfter = await RunningAsync(db, automationIds, cancellationToken).ConfigureAwait(false);
        var changes = plans.Select(plan => ChangeOf(plan, runningBefore, runningAfter, now)).OfType<HoldChange>().ToArray();
        await NoteRunChangesAsync(db, changes, now, cancellationToken).ConfigureAwait(false);
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new Settlement(plans, changes);
    }

    internal static async Task<IReadOnlyList<HoldPlan>> PlanAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        HoldSettling settling, CancellationToken cancellationToken, WorkflowClosureLookup? closures = null,
        Func<Guid, string?>? nameOf = null, InputsPublish? publish = null)
    {
        var automations = await db.Automations.AsNoTracking().AsSplitQuery()
            .Include(automation => automation.Triggers).Include(automation => automation.Holds)
            .Where(automation => automationIds.Contains(automation.Id)).OrderBy(automation => automation.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (automations.Count == 0) return [];

        closures ??= await WorkflowClosureLookup.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        var errors = await AutomationModelBlock.CountErrorsAsync(db, automationIds, closures, cancellationToken).ConfigureAwait(false);
        var causes = await AutomationModelBlock.CausesAsync(db, errors.Keys.ToArray(), closures, cancellationToken).ConfigureAwait(false);
        await using var workflowDb = WorkflowClosureLookup.WorkflowContextOver(db);
        if (db.Database.CurrentTransaction is { } transaction)
            await workflowDb.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        var misses = (await MissingReferenceReader.ForAutomationsAsync(db, workflowDb, automations, cancellationToken).ConfigureAwait(false))
            .SelectMany(group => group).Where(miss => miss.Kind == MissingReferenceKind.Device).ToLookup(miss => miss.ObjectId);
        bool JudgesInputs(Automation automation) => Stored(automation, AutomationDisabledReasons.WorkflowInputsChanged) is not null
            || automation.WorkflowId == publish?.WorkflowId;
        var inputsHeld = automations.Where(JudgesInputs).Select(automation => automation.WorkflowId).Distinct().ToArray();
        var declared = inputsHeld.Length == 0
            ? []
            : await workflowDb.Workflows.Where(workflow => inputsHeld.Contains(workflow.Id))
                .Join(workflowDb.WorkflowVersions, workflow => workflow.CurrentVersionId, version => (Guid?)version.Id,
                    (workflow, version) => new { workflow.Id, version.InputParametersJson })
                .ToDictionaryAsync(item => item.Id, item => item.InputParametersJson, cancellationToken).ConfigureAwait(false);

        return automations.Select(automation =>
        {
            var verdicts = new Dictionary<string, HoldVerdict>
            {
                [AutomationDisabledReasons.DeviceModel] = errors.ContainsKey(automation.Id)
                    ? new HoldVerdict.Held(causes.GetValueOrDefault(automation.Id))
                    : new HoldVerdict.Free(),
                [AutomationDisabledReasons.DeviceRemoved] = JudgeRemovedDevice(automation, misses[automation.Id], nameOf),
            };
            if (JudgesInputs(automation))
                verdicts[AutomationDisabledReasons.WorkflowInputsChanged] = JudgeInputs(
                    Stored(automation, AutomationDisabledReasons.WorkflowInputsChanged),
                    automation.WorkflowId == publish?.WorkflowId ? publish : null,
                    declared.GetValueOrDefault(automation.WorkflowId), automation.InputParametersJson);
            return PlanOf(automation, verdicts, settling);
        }).ToArray();
    }

    private static AutomationHold? Stored(Automation automation, string reason) =>
        automation.Holds.SingleOrDefault(hold => hold.Reason == reason);

    private static HoldVerdict JudgeRemovedDevice(Automation automation, IEnumerable<MissingReference> misses, Func<Guid, string?>? nameOf)
    {
        var blocking = RemovedDeviceStopPlan.Blocking(automation, misses);
        if (blocking.Count == 0) return new HoldVerdict.Free();
        var devices = blocking.Select(miss => miss.TargetId).ToArray();
        if (nameOf is not null && devices.All(device => nameOf(device) is not null))
            return new HoldVerdict.Held(RemovedDeviceStopPlan.Detail(devices, nameOf));
        if (Stored(automation, AutomationDisabledReasons.DeviceRemoved)?.Detail is { } kept) return new HoldVerdict.Held(kept);
        return new HoldVerdict.Held(nameOf is null ? null : RemovedDeviceStopPlan.Detail(devices, nameOf));
    }

    private static HoldVerdict JudgeInputs(AutomationHold? stored, InputsPublish? publish, string? declaredInputs,
        string? automationInputs)
    {
        var verdict = JudgeInputsAgainst(stored is null ? publish?.PreviousInputs : stored.InputsBaselineJson,
            declaredInputs, automationInputs);
        return (verdict, stored, publish) is (HoldVerdict.Free, { InputsBaselineJson: null }, { } published)
            ? JudgeInputsAgainst(published.PreviousInputs, declaredInputs, automationInputs)
            : verdict;
    }

    private static HoldVerdict JudgeInputsAgainst(string? baselineInputs, string? declaredInputs, string? automationInputs) =>
        WorkflowInputSignatureChange.Between(baselineInputs, declaredInputs).BreakageFor(automationInputs) is { } breakage
            ? new HoldVerdict.Held(breakage, baselineInputs)
            : new HoldVerdict.Free();

    private static HoldPlan PlanOf(Automation automation, Dictionary<string, HoldVerdict> verdicts, HoldSettling settling)
    {
        var place = new List<HoldPlacement>();
        var lift = new List<string>();
        foreach (var (reason, verdict) in verdicts.OrderBy(item => RankOf(item.Key)))
        {
            var stored = Stored(automation, reason);
            switch (verdict)
            {
                case HoldVerdict.Held held when stored is null || stored.Detail != AutomationHold.BoundDetail(held.Detail)
                                                              || stored.InputsBaselineJson != held.BaselineInputs:
                    place.Add(new HoldPlacement(reason, AutomationHold.BoundDetail(held.Detail), held.BaselineInputs));
                    break;
                case HoldVerdict.Free when stored is not null && settling == HoldSettling.PlaceAndLift:
                    lift.Add(reason);
                    break;
            }
        }

        return new HoldPlan(automation, place, lift);
    }

    private static async Task<HashSet<Guid>> RunningAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        CancellationToken cancellationToken) =>
        (await db.Automations.AsNoTracking().Where(AutomationRun.Rule).Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => automation.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();

    private static async Task WriteAsync(ReeveDbContext db, HoldPlan plan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var automationId = plan.Automation.Id;
        foreach (var hold in plan.Place)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO automation.automation_holds (automation_id, reason, detail, placed_at, inputs_baseline_json)
                VALUES ({automationId}, {hold.Reason}, CAST({hold.Detail} AS text), {now}, CAST({hold.BaselineInputs} AS text))
                ON CONFLICT (automation_id, reason) DO UPDATE
                SET detail = EXCLUDED.detail, inputs_baseline_json = EXCLUDED.inputs_baseline_json
                """, cancellationToken).ConfigureAwait(false);
        }

        if (plan.Lift.Count > 0)
            await db.AutomationHolds.Where(hold => hold.AutomationId == automationId && plan.Lift.Contains(hold.Reason))
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static HoldChange? ChangeOf(HoldPlan plan, HashSet<Guid> runningBefore, HashSet<Guid> runningAfter, DateTimeOffset now)
    {
        var (id, name) = (plan.Automation.Id, plan.Automation.Name);
        return (runningBefore.Contains(id), runningAfter.Contains(id)) switch
        {
            (true, false) => new HoldChange.Stopped(id, name, now, plan.HoldsAfter()),
            (false, true) => new HoldChange.Resumed(id, name, now, plan.Lift),
            (false, false) when plan.Automation.IsEnabled => new HoldChange.Reworded(id, name, now, plan.HoldsAfter()),
            _ => null,
        };
    }

    private static async Task NoteRunChangesAsync(ReeveDbContext db, IReadOnlyCollection<HoldChange> changes, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var changed = changes.Where(change => change is not HoldChange.Reworded).Select(change => change.AutomationId).ToArray();
        if (changed.Length == 0) return;
        foreach (var automation in await db.Automations.Where(item => changed.Contains(item.Id)).ToListAsync(cancellationToken).ConfigureAwait(false))
            automation.NoteRunChange(now);
        foreach (var resumed in changes.OfType<HoldChange.Resumed>())
            db.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), null, "automation.resumed", "Automation",
                $"automation.resumed on Automation ({resumed.AutomationId})",
                JsonSerializer.Serialize(new { Reason = string.Join(", ", resumed.LiftedReasons) }), now));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
