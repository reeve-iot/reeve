using System.Globalization;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class PluginRollActions(
    IWorkloadUpdateReadService updates,
    IWorkloadInstanceRepository workloads,
    IPluginRollTurns turns,
    IAuditWriter audit) : IPluginRollActions
{
    public const string RetriedAction = "workload.update.roll.retried";
    public const string GivenUpAction = "workload.update.roll.given_up";
    public const string AuditEntityType = "workload-update";
    public const string GiveUpAccepted = "given up, unless the update completes first — see its status";

    public async Task<PluginRollActionResult> ReadAsync(Guid intentId, CancellationToken cancellationToken)
    {
        var intent = await updates.GetIntentAsync(intentId, cancellationToken).ConfigureAwait(false);
        if (intent is null)
        {
            return PluginRollActionResult.NotFound($"Update intent {intentId} not found.");
        }

        var type = await TypeOfAsync(intent, cancellationToken).ConfigureAwait(false);
        if (type is null)
        {
            return PluginRollActionResult.NotFound($"Update {intentId} has no module instance to roll.");
        }

        var row = await turns.ReadAsync(type, cancellationToken).ConfigureAwait(false);
        return row is not null && row.IntentId == intentId
            ? new PluginRollActionResult { Status = PluginRollActionStatus.Ok, Message = "ok", Roll = View(type, row) }
            : PluginRollActionResult.NotFound(NotOwned(intentId, type, row));
    }

    public async Task<PluginRollActionResult> RetryAsync(
        Guid intentId, Guid haltId, Guid actorUserId, CancellationToken cancellationToken)
    {
        var (refusal, type, row) = await PreconditionsAsync(intentId, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var shown = View(type!, row!);
        if (!row!.Halted)
        {
            return PluginRollActionResult.Conflict("Nothing to retry: the plugin roll is not halted.", shown);
        }

        if (row.ShownHaltId != haltId)
        {
            return PluginRollActionResult.Conflict(
                $"Halt {haltId} is not the halt the plugin roll shows now ({shown.HaltId}); read it again before retrying.",
                shown);
        }

        if (!await turns.RetryAsync(type!, intentId, haltId, Actor(actorUserId), cancellationToken).ConfigureAwait(false))
        {
            return await LostRaceAsync(intentId, type!, cancellationToken).ConfigureAwait(false);
        }

        await audit.WriteAsync(
            new AuditEntry(actorUserId, RetriedAction, AuditEntityType, intentId, Metadata(type!, row, haltId)),
            cancellationToken).ConfigureAwait(false);
        return await AcceptedAsync(
            intentId, type!, $"Halt {haltId} retried: its faults are acknowledged and the walk sends the next turn.",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PluginRollActionResult> GiveUpAsync(Guid intentId, Guid actorUserId, CancellationToken cancellationToken)
    {
        var (refusal, type, row) = await PreconditionsAsync(intentId, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!await turns.GiveUpAsync(type!, intentId, Actor(actorUserId), cancellationToken).ConfigureAwait(false))
        {
            return await LostRaceAsync(intentId, type!, cancellationToken).ConfigureAwait(false);
        }

        await audit.WriteAsync(
            new AuditEntry(actorUserId, GivenUpAction, AuditEntityType, intentId, Metadata(type!, row!, row!.ShownHaltId)),
            cancellationToken).ConfigureAwait(false);
        return await AcceptedAsync(intentId, type!, GiveUpAccepted, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(PluginRollActionResult? Refusal, string? Type, PluginRollRow? Row)> PreconditionsAsync(
        Guid intentId, CancellationToken cancellationToken)
    {
        var intent = await updates.GetIntentAsync(intentId, cancellationToken).ConfigureAwait(false);
        if (intent is null)
        {
            return (PluginRollActionResult.NotFound($"Update intent {intentId} not found."), null, null);
        }

        if (intent.IsTerminal)
        {
            return (PluginRollActionResult.Conflict($"Update {intentId} has ended ({intent.Outcome})."), null, null);
        }

        if (!string.Equals(intent.CurrentStage, PluginRollStage.StageId, StringComparison.Ordinal))
        {
            return (PluginRollActionResult.Conflict(
                $"Update {intentId} is at {intent.CurrentStage ?? "no stage yet"}, not at {PluginRollStage.StageId}."),
                null, null);
        }

        var type = await TypeOfAsync(intent, cancellationToken).ConfigureAwait(false);
        if (type is null)
        {
            return (PluginRollActionResult.Conflict($"Update {intentId} has no module instance to roll."), null, null);
        }

        var row = await turns.ReadAsync(type, cancellationToken).ConfigureAwait(false);
        if (row is null || row.IntentId != intentId)
        {
            return (PluginRollActionResult.Conflict(NotOwned(intentId, type, row)), type, null);
        }

        var view = View(type, row);
        if (row.GivenUp)
        {
            return (PluginRollActionResult.Conflict(
                $"The plugin roll was already given up by {row.GivenUpBy} at {Time(row.GivenUpAtUtc)}.", view), type, row);
        }

        if (!row.Released && (row.Live || row.FenceMayStand))
        {
            var why = row.Live
                ? $"{row.ReplicaId}'s turn is still running"
                : $"{row.ReplicaId}'s turn did not finish and a fence it raised may still stand";
            return (PluginRollActionResult.Conflict($"{why}; try again after {Time(row.FenceBoundUtc)}.", view) with
            {
                NotBeforeUtc = row.FenceBoundUtc,
            }, type, row);
        }

        return (null, type, row);
    }

    private async Task<string?> TypeOfAsync(WorkloadUpdateIntentResponse intent, CancellationToken cancellationToken)
    {
        var rows = await workloads.ListByPluginInstanceAsync(intent.GroupInstanceId, cancellationToken).ConfigureAwait(false);
        return rows.Select(row => row.GroupId).FirstOrDefault()?.Trim().ToLowerInvariant();
    }

    private async Task<PluginRollActionResult> LostRaceAsync(Guid intentId, string type, CancellationToken cancellationToken)
    {
        var now = await turns.ReadAsync(type, cancellationToken).ConfigureAwait(false);
        return now is not null && now.IntentId == intentId
            ? PluginRollActionResult.Conflict(
                $"The plugin roll changed while this request ran; it now shows halt {now.ShownHaltId?.ToString() ?? "none"}.",
                View(type, now))
            : PluginRollActionResult.Conflict(NotOwned(intentId, type, now));
    }

    private async Task<PluginRollActionResult> AcceptedAsync(
        Guid intentId, string type, string message, CancellationToken cancellationToken)
    {
        var now = await turns.ReadAsync(type, cancellationToken).ConfigureAwait(false);
        return new PluginRollActionResult
        {
            Status = PluginRollActionStatus.Ok,
            Message = message,
            Roll = now is not null && now.IntentId == intentId ? View(type, now) : null,
        };
    }

    private static string NotOwned(Guid intentId, string type, PluginRollRow? row) => row is null
        ? $"The plugin roll of '{type}' has not started for update {intentId}."
        : $"The plugin roll of '{type}' belongs to update {row.IntentId}, not {intentId}.";

    private static string Actor(Guid actorUserId) => actorUserId.ToString("D");

    private static string Time(DateTimeOffset? at) => at?.ToString("O", CultureInfo.InvariantCulture) ?? "an unknown time";

    private static object Metadata(string type, PluginRollRow row, Guid? haltId) => new
    {
        PluginTypeId = type,
        row.TargetVersion,
        HaltId = haltId,
        row.HaltedReplicaId,
        row.HaltedReason,
    };

    internal static PluginRollResponse View(string type, PluginRollRow row) => new()
    {
        IntentId = row.IntentId,
        PluginTypeId = type,
        TargetVersion = row.TargetVersion,
        TurnId = row.TurnId,
        ReplicaId = row.ReplicaId,
        Outcome = row.Outcome,
        OutcomeReason = row.OutcomeReason,
        Live = row.Live,
        Released = row.Released,
        FenceBoundUtc = row.FenceBoundUtc,
        Halted = row.Halted,
        HaltId = row.ShownHaltId,
        HaltedReplicaId = row.Halted ? row.HaltedReplicaId : null,
        HaltedReason = row.HaltedReason,
        Faults = row.HaltedFaults
            .OrderBy(fault => fault.Key, StringComparer.Ordinal)
            .Select(fault => new PluginRollFault
            {
                Key = fault.Key,
                ReplicaId = fault.Value.ReplicaId,
                LatestSequence = fault.Value.LatestSequence,
                Count = fault.Value.Count,
                Reason = fault.Value.Reason,
            })
            .ToList(),
        RetriedAtUtc = row.RetriedAtUtc,
        GivenUp = row.GivenUp,
        GivenUpBy = row.GivenUpBy,
        GivenUpAtUtc = row.GivenUpAtUtc,
    };
}
