using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Pipeline;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Workloads.ModuleSwap;

public sealed class PluginRollStage(
    Lazy<IModuleSwapCoordinator> coordinator,
    IPluginRollTurns turns,
    IPluginRollCensus census,
    IHostBuildConsensus hostBuilds,
    IPluginRuntimeState runtimeState,
    ReplicaProcessIdentity process,
    IOwnershipCoordinationMode coordinationMode,
    IReplicaIdentity identity,
    IHostApplicationLifetime lifetime,
    IPluginInstallPublisher publisher,
    IPluginRollLocalTurnQueue localTurns,
    IOptions<PluginRollOptions> options,
    IServiceScopeFactory scopes,
    IWorkloadDiagnosticsSinkFactory diagnostics,
    IPluginRollAlertClearer rollAlertClearer,
    IPluginArtifactRetention artifactRetention,
    IWorkloadClock clock,
    ILogger<PluginRollStage> logger) : IStage<WorkloadUpdateStageContext>
{
    public const string StageId = "stage.host.plugin-roll";

    private readonly RollMemory _memory = new();
    private readonly ConcurrentDictionary<Guid, RaisedLag> _raisedLag = new();
    private int _warnedUnclusteredFleetSize;

    public string Id => StageId;

    public StagePlacement Placement => StagePlacement.After(WorkloadUpdateStages.CommitVersion);

    public StageReversibility Reversibility =>
        StageReversibility.IrreversibleOnceEntered("a certified N+1 may have forward-migrated data");

    public StageBudget Budget => StageBudget.None;

    public async ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (RunsNoPlugin(context))
        {
            return StageOutcome.Done;
        }

        if (context.Cohort is { Ordinal: > 0 } cohort)
        {
            return await CohortUpAsync(cohort, cancellationToken).ConfigureAwait(false);
        }

        var pluginTypeId = PluginTypeOf(context);
        var facts = await GatherAsync(context, pluginTypeId, cancellationToken).ConfigureAwait(false);
        if (RollTable.BeforeFaultWrite(facts) is { } early)
        {
            return await ActAsync(early, context, pluginTypeId, facts, memory: null, cancellationToken).ConfigureAwait(false);
        }

        facts = await RecordFaultsAsync(facts, pluginTypeId, cancellationToken).ConfigureAwait(false);
        var memory = facts.Row is { } row
            ? _memory.Scope(context.IntentId, row.TurnId, row.RetriedAtUtc, cancellationToken)
            : null;
        var step = memory is null
            ? RollTable.BeforeFaultWrite(facts)!
            : RollTable.Decide(facts, memory, clock.UtcNow, options.Value);
        return await ActAsync(step, context, pluginTypeId, facts, memory, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StageOutcome> CohortUpAsync(WorkloadUpdateCohortPlace cohort, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var members = await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateIntentRepository>()
            .GetCohortAsync(cohort.CohortId, cancellationToken).ConfigureAwait(false);
        var first = members.FirstOrDefault(member => member.CohortOrdinal == 0);
        if (first is null)
        {
            return StageOutcome.Failed("The first cohort member is missing; its plugin roll cannot be confirmed.");
        }

        return FirstMemberRollOutcome(first);
    }

    private static StageOutcome FirstMemberRollOutcome(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadUpdateIntent first)
    {
        var journal = first.ReadStageJournal();
        if (journal.Verdict == Reeve.Workloads.Abstractions.Domain.Entities.Documents.WorkloadDocumentVerdict.Absent)
        {
            return first.IsTerminal
                ? StageOutcome.Failed("The first cohort member ended before its plugin roll was recorded.")
                : StageOutcome.Working("Waiting for the first cohort member's plugin roll to start.");
        }

        if (journal.Verdict != Reeve.Workloads.Abstractions.Domain.Entities.Documents.WorkloadDocumentVerdict.Value
            || journal.Value is null)
        {
            return StageOutcome.Failed("The first cohort member's stage journal cannot confirm its plugin roll.");
        }

        var rollEntry = journal.Value.Entries.LastOrDefault(entry => entry.StageId == StageId);
        if (rollEntry is null)
        {
            return first.IsTerminal
                ? StageOutcome.Failed("The first cohort member ended before its plugin roll completed.")
                : StageOutcome.Working("Waiting for the first cohort member's plugin roll to start.");
        }

        if (rollEntry.Direction == PipelineDirection.Forward && rollEntry.State == StageEntryState.Done)
        {
            return StageOutcome.Done;
        }

        if (!first.IsTerminal
            && rollEntry.Direction == PipelineDirection.Forward
            && rollEntry.State == StageEntryState.Working)
        {
            return StageOutcome.Working(rollEntry.Detail
                ?? "Waiting for the first cohort member's plugin roll to finish.");
        }

        var detail = string.IsNullOrWhiteSpace(rollEntry.Detail) ? "" : $": {rollEntry.Detail}";
        return StageOutcome.Failed($"The first cohort member's plugin roll did not finish successfully{detail}");
    }

    public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(context is not null && RunsNoPlugin(context)
            ? StageOutcome.Done
            : StageOutcome.Failed(
                $"{StageId} cannot be undone: the fleet may already run the new plugin version, and nothing unloads it."));

    internal static bool RunsNoPlugin(WorkloadUpdateStageContext context)
        => string.Equals(context.SourceKey, Reeve.Infrastructure.Applications.ApplicationManifestSource.SourceKey, StringComparison.Ordinal);

    internal static string PluginTypeOf(WorkloadUpdateStageContext context) => context.GroupId;

    internal static string LagCode(string workloadId) => $"workload.{workloadId}.module_swap_incomplete";

    private async Task<RollFacts> GatherAsync(
        WorkloadUpdateStageContext context, string pluginTypeId, CancellationToken cancellationToken)
    {
        var roll = options.Value;
        var facts = new RollFacts
        {
            IntentId = context.IntentId,
            TargetVersion = context.ToVersion,
            SelfId = identity.ReplicaId,
            SelfIncarnation = process.Local.ProcessId,
            Stopping = lifetime.ApplicationStopping.IsCancellationRequested,
            MultiReplica = coordinationMode.IsClustered,
            FleetSize = 1,
        };
        if (facts.Stopping)
        {
            return facts;
        }

        if (!coordinationMode.IsClustered && roll.FleetSize is > 1
            && Interlocked.Exchange(ref _warnedUnclusteredFleetSize, 1) == 0)
            logger.LogWarning("{Setting} is greater than one on an unclustered host; plugin rolls use a fleet of one.",
                $"{PluginRollOptions.SectionName}:FleetSize");
        facts = facts with { FleetSize = PluginRollFleet.SizeOf(roll, coordinationMode.IsClustered) };
        facts = await AdoptAsync(facts, pluginTypeId, cancellationToken).ConfigureAwait(false);
        if (facts.Row is null || facts.OwnedByAnother is not null)
        {
            return facts;
        }

        string? pinError = null;
        try
        {
            await coordinator.Value.CommitAsync(context.SourceKey, pluginTypeId, context.ToVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            pinError = ex.Message;
        }

        HostBuildSplit? split;
        try
        {
            split = await hostBuilds.FindSplitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            split = new HostBuildSplit(ex.Message, IsReadFault: true);
        }

        IReadOnlyList<RollCensusMember>? members = null;
        string? censusFault = null;
        try
        {
            members = await census.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            censusFault = ex.Message;
        }

        TypeRuntimeState? own = null;
        string? ownFault = null;
        try
        {
            own = runtimeState.Read(pluginTypeId);
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            ownFault = ex.Message;
        }

        Dictionary<string, ReplicaTypeReport?>? reports = null;
        string? reportFault = null;
        try
        {
            if (members is not null)
            {
                coordinator.Value.RetainReports([.. members.Select(m => m.ReplicaId)], roll.ReplicaLiveness);
            }

            reports = (members ?? [])
                .Where(m => !string.Equals(m.ReplicaId, facts.SelfId, StringComparison.Ordinal))
                .ToDictionary(
                    m => m.ReplicaId,
                    m => coordinator.Value.ReadReport(m.ReplicaId, pluginTypeId, m.Incarnation),
                    StringComparer.Ordinal);
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            reportFault = ex.Message;
        }

        return facts with
        {
            PinCommitError = pinError,
            Split = split,
            Census = members,
            CensusFault = censusFault,
            FleetSize = facts.FleetSize,
            Own = own,
            OwnFault = ownFault,
            Reports = reports,
            ReportFault = reportFault,
        };
    }

    private async Task<RollFacts> AdoptAsync(RollFacts facts, string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            var row = await turns.ReadAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
            if (row is not null && row.IntentId == facts.IntentId)
            {
                return facts with { Row = row };
            }

            if (row is not null && !await HasEndedAsync(row.IntentId, cancellationToken).ConfigureAwait(false))
            {
                return facts with { Row = row, OwnedByAnother = $"{row.IntentId}: that update has not ended" };
            }

            await turns.AdoptAsync(pluginTypeId, facts.IntentId, facts.TargetVersion, row?.IntentId, cancellationToken)
                .ConfigureAwait(false);
            var adopted = await turns.ReadAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
            return adopted is null || adopted.IntentId == facts.IntentId
                ? facts with { Row = adopted }
                : facts with { Row = adopted, OwnedByAnother = $"{adopted.IntentId}: {WhyNotAdopted(adopted, row)}" };
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            return facts with { RowFault = ex.Message };
        }
    }

    private async Task<bool> HasEndedAsync(Guid intentId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var intent = await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateReadService>()
            .GetIntentAsync(intentId, cancellationToken).ConfigureAwait(false);
        return intent is null || intent.IsTerminal;
    }

    private static string WhyNotAdopted(PluginRollRow row, PluginRollRow? checkedRow) =>
        row.IntentId != checkedRow?.IntentId ? "another update adopted it first"
        : row.Live ? "its turn is live"
        : row.FenceMayStand ? $"its fence may stand until {row.FenceBoundUtc:u}"
        : "it was not adopted";

    private async Task<RollFacts> RecordFaultsAsync(RollFacts facts, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (!RollTable.CanComputeFaults(facts))
        {
            return facts;
        }

        var row = facts.Row!;
        var unacknowledged = RollFaults.Unacknowledged(
            facts.TargetVersion, RollTable.PeerReports(facts), facts.Own!, facts.SelfId, facts.SelfIncarnation, row.Acknowledged);
        if (RollFaults.Plan(unacknowledged, row.HaltedFaults) is not { } plan)
        {
            return facts with { FaultWrite = RollFaultWriteResult.NothingToWrite };
        }

        var haltId = plan.AddsKey || row.HaltId is null ? Guid.NewGuid() : row.HaltId.Value;
        var first = plan.Faults.OrderBy(f => f.Key, StringComparer.Ordinal).First().Value;
        var replica = plan.FirstNewReplicaId ?? first.ReplicaId;
        var reason = $"failed at {facts.TargetVersion}: {plan.FirstNewReason ?? first.Reason}";
        try
        {
            var written = await turns.RecordFaultsAsync(
                pluginTypeId, facts.IntentId, row.HaltId, plan.Faults, haltId, reason, replica, cancellationToken)
                .ConfigureAwait(false);
            if (written is null)
            {
                return facts with { FaultWrite = RollFaultWriteResult.NoMatch };
            }
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            return facts with { FaultWrite = RollFaultWriteResult.Threw(ex.Message) };
        }

        try
        {
            var reread = await turns.ReadAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
            return facts with { Row = reread, FaultWrite = RollFaultWriteResult.Written };
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            return facts with { RowFault = ex.Message, FaultWrite = RollFaultWriteResult.Written };
        }
    }

    private async Task<StageOutcome> ActAsync(
        RollStep step,
        WorkloadUpdateStageContext context,
        string pluginTypeId,
        RollFacts facts,
        RollMemory.Entry? memory,
        CancellationToken cancellationToken)
    {
        var sink = diagnostics.Create(context.GroupInstanceId);
        switch (step)
        {
            case RollStep.Done:
                await ClearLagAsync(context, rollAlertClearer, cancellationToken).ConfigureAwait(false);
                _raisedLag.TryRemove(context.IntentId, out _);
                _memory.Forget(context.IntentId);

                if (Guid.TryParse(context.SourceKey, out var repositoryId))
                {
                    var toVersion = context.ToVersion;
                    var fromVersion = context.FromVersion;
                    _ = Task.Run(() => artifactRetention.ReclaimAsync(
                        repositoryId, pluginTypeId, toVersion, fromVersion, CancellationToken.None), CancellationToken.None);
                }

                return StageOutcome.Done;
            case RollStep.Failed failed:
                await ClearLagAsync(context, rollAlertClearer, cancellationToken).ConfigureAwait(false);
                _raisedLag.TryRemove(context.IntentId, out _);
                return StageOutcome.Failed(failed.Detail);
        }

        var working = (RollStep.Working)step;
        var detail = working.Detail;
        var alertDetail = working.AlertDetail ?? working.Detail;
        var now = clock.UtcNow;
        if (working.SendTurnTo is { } head && memory is not null)
        {
            var sendError = await SendTurnAsync(context, pluginTypeId, head, cancellationToken).ConfigureAwait(false);
            if (sendError is null)
            {
                memory.MarkSent(head, now);
            }
            else
            {
                detail = $"{detail}; the turn could not be sent: {sendError}";
                alertDetail = $"{alertDetail}; the turn could not be sent: {sendError}";
            }
        }

        if (working.Nudge && memory is not null)
        {
            await coordinator.Value.RequestFleetReAnnounceAsync(cancellationToken).ConfigureAwait(false);
            memory.MarkAsked(facts, now);
        }

        var halted = facts.Row is { Halted: true } row && row.IntentId == context.IntentId;
        var raised = new RaisedLag(working.Lag, alertDetail, halted, cancellationToken);
        if (!_raisedLag.TryGetValue(context.IntentId, out var last) || last != raised)
        {
            await RaiseLagAsync(sink, context, pluginTypeId, working.Lag, alertDetail, halted, cancellationToken).ConfigureAwait(false);
            _raisedLag[context.IntentId] = raised;
        }

        return StageOutcome.Working(detail);
    }

    private async Task<string?> SendTurnAsync(
        WorkloadUpdateStageContext context, string pluginTypeId, string head, CancellationToken cancellationToken)
    {
        var turn = new PluginInstallEvent(
            context.SourceKey, pluginTypeId, context.ToVersion, PluginLoaderKind.Native.ToString(), identity.ReplicaId,
            TargetReplicaId: head, IntentId: context.IntentId);
        if (string.Equals(head, identity.ReplicaId, StringComparison.Ordinal))
        {
            localTurns.TryEnqueue(turn);
            return null;
        }

        try
        {
            await publisher.PublishAsync(turn, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (NotCancelled(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Plugin roll: the turn of '{PluginTypeId}' {Version} could not be sent to {Replica}.",
                pluginTypeId, context.ToVersion, head);
            return ex.Message;
        }
    }

    private static async Task ClearLagAsync(
        WorkloadUpdateStageContext context, IPluginRollAlertClearer rollAlertClearer, CancellationToken cancellationToken)
    {
        foreach (var workload in context.Workloads)
        {
            await rollAlertClearer.ClearRollAsync(context.GroupInstanceId, LagCode(workload.WorkloadId), context.IntentId,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RaiseLagAsync(
        IWorkloadDiagnosticsSink sink,
        WorkloadUpdateStageContext context,
        string pluginTypeId,
        RollLag lag,
        string detail,
        bool halted,
        CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, object?>
        {
            ["intentId"] = context.IntentId.ToString("D"),
            ["halted"] = halted,
            ["pluginTypeId"] = pluginTypeId,
            ["targetVersion"] = context.ToVersion,
            ["replicaId"] = lag.Replica,
            ["haltId"] = lag.HaltId?.ToString(),
        };

        foreach (var workload in context.Workloads)
        {
            await sink.RaiseAsync(
                new WorkloadDiagnostic
                {
                    Code = LagCode(workload.WorkloadId),
                    Severity = WorkloadDiagnosticSeverity.Warning,
                    Message = $"The plugin roll of '{workload.WorkloadId}' to {context.ToVersion} has not finished: {detail}.",
                    FixHint = FixHint(lag, context.FromVersion),
                    Metadata = metadata,
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static string FixHint(RollLag lag, string? fromVersion) => lag.Hint switch
    {
        RollFixHint.HaltedBuildRefused =>
            "The pool refused the release's build, and Retry does not change that: it acknowledges the refusal, and "
            + "the roll can then end with the refused version pinned. Give up to end the update, then install "
            + $"{fromVersion}, the version the type had before.",
        RollFixHint.Halted =>
            $"The walk is halted. Fix the cause, then Retry the update's roll with halt {lag.HaltId}; or Give up to end "
            + "the update where it stands and fix forward with another version.",
        RollFixHint.HaltedDidNotFinish =>
            $"{lag.Replica} did not finish its turn. Restart that replica if it is still running, then Retry the update's "
            + $"roll with halt {lag.HaltId}; or Give up to end the update where it stands and fix forward with another version.",
        RollFixHint.HaltedRepeatingFault =>
            $"A fault acknowledged before has repeated. Fix it and Retry with halt {lag.HaltId}, disable the failing "
            + "instance and Retry, or Give up to end the update where it stands and fix forward with another version.",
        RollFixHint.WaitingNotStarted =>
            $"{lag.Replica} is sent its turn but does not start it. Restart that replica: a turn that hung holds its "
            + "install lock until its process ends. Or Give up to end the update where it stands.",
        RollFixHint.WaitingDidNotRun =>
            $"{lag.Replica} could not run its turn and is sent it again after a pause. Fix the reason shown, or Give up "
            + "to end the update where it stands.",
        RollFixHint.WaitingHostRollout =>
            "The walk waits while the replicas run different host builds. Finish the host rollout, or Give up to end "
            + "the update where it stands.",
        RollFixHint.WaitingFleet =>
            "The walk waits until as many replicas are live as the fleet size. Let the missing replicas come up, Give up "
            + "to end the update where it stands, or correct the fleet size and restart the leader if it is wrong.",
        _ => "The fleet reloads one replica at a time and goes on by itself. If it stays here, check the named "
            + "replica's plugin host logs.",
    };

    private sealed record RaisedLag(RollLag Lag, string Detail, bool Halted, CancellationToken Tenure);

    private static bool NotCancelled(Exception ex, CancellationToken cancellationToken) =>
        !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested);
}
