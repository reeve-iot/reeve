using System.Globalization;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed record RollCensusMember(string ReplicaId, Guid Incarnation);

public sealed record RollFacts
{
    public required Guid IntentId { get; init; }

    public required string TargetVersion { get; init; }

    public required string SelfId { get; init; }

    public required Guid SelfIncarnation { get; init; }

    public required bool Stopping { get; init; }

    public string? RowFault { get; init; }

    public PluginRollRow? Row { get; init; }

    public string? OwnedByAnother { get; init; }

    public string? PinCommitError { get; init; }

    public HostBuildSplit? Split { get; init; }

    public IReadOnlyList<RollCensusMember>? Census { get; init; }

    public string? CensusFault { get; init; }

    public bool MultiReplica { get; init; }

    public TypeRuntimeState? Own { get; init; }

    public string? OwnFault { get; init; }

    public IReadOnlyDictionary<string, ReplicaTypeReport?>? Reports { get; init; }

    public string? ReportFault { get; init; }

    public RollFaultWriteResult FaultWrite { get; init; } = RollFaultWriteResult.NotAttempted;

    public required int FleetSize { get; init; }
}

public enum RollFaultWriteKind
{
    NotAttempted,
    NothingToWrite,
    Written,
    NoMatch,
    Threw,
}

public sealed record RollFaultWriteResult(RollFaultWriteKind Kind, string? Error = null)
{
    public static RollFaultWriteResult NotAttempted { get; } = new(RollFaultWriteKind.NotAttempted);

    public static RollFaultWriteResult NothingToWrite { get; } = new(RollFaultWriteKind.NothingToWrite);

    public static RollFaultWriteResult Written { get; } = new(RollFaultWriteKind.Written);

    public static RollFaultWriteResult NoMatch { get; } = new(RollFaultWriteKind.NoMatch);

    public static RollFaultWriteResult Threw(string error) => new(RollFaultWriteKind.Threw, error);
}

public abstract record RollStep
{
    private RollStep()
    {
    }

    public sealed record Working(string Detail, RollLag Lag, string? SendTurnTo = null, bool Nudge = false, string? AlertDetail = null) : RollStep;

    public sealed record Done : RollStep;

    public sealed record Failed(string Detail) : RollStep;
}

public sealed record RollLag(string? Replica, Guid? HaltId, RollFixHint Hint);

public enum RollFixHint
{
    Waiting,
    WaitingNotStarted,
    WaitingDidNotRun,
    WaitingHostRollout,
    WaitingFleet,
    Halted,
    HaltedDidNotFinish,
    HaltedRepeatingFault,
    HaltedBuildRefused,
}

public static class RollTable
{
    public static RollStep? BeforeFaultWrite(RollFacts facts)
    {
        if (facts.Stopping)
        {
            return Wait("this replica is stopping; the next leader carries on");
        }

        if (facts.RowFault is not null || facts.Row is not { } row)
        {
            return Wait($"the claim row could not be read: {facts.RowFault ?? "no row after the adoption"}");
        }

        var owner = facts.OwnedByAnother
            ?? (row.IntentId != facts.IntentId ? $"{row.IntentId}: it was not adopted" : null);
        if (owner is not null)
        {
            return Wait($"the row belongs to update {owner}");
        }

        return row.GivenUp ? new RollStep.Failed(GiveUpDetail(facts, row)) : null;
    }

    public static RollStep Decide(
        RollFacts facts, RollMemory.Entry memory, DateTimeOffset now, PluginRollOptions options)
    {
        if (BeforeFaultWrite(facts) is { } early)
        {
            return early;
        }

        var row = facts.Row!;
        if (Fault(facts) is { } fault)
        {
            return Wait(fault);
        }

        if (facts.FaultWrite.Kind == RollFaultWriteKind.NoMatch)
        {
            return Wait("the halt changed; deciding again");
        }

        if (facts.Split is { } split)
        {
            return Wait(
                $"the live replicas run different host builds; waiting for the host rollout ({split.Description})",
                hint: RollFixHint.WaitingHostRollout);
        }

        if (row.Halted)
        {
            return Halted(facts, row);
        }

        if (row.Live)
        {
            var age = row.Age is { } claimed ? $"{(int)claimed.TotalSeconds}s" : "just claimed";
            return new RollStep.Working($"{row.ReplicaId}'s turn, {age}", Waiting(row.ReplicaId), AlertDetail: $"{row.ReplicaId}'s turn is running");
        }

        var census = facts.Census!;
        if (census.Count < facts.FleetSize)
        {
            return Wait($"waiting for the fleet: {census.Count} of {facts.FleetSize} replicas live; restore the missing replica or Give up",
                hint: RollFixHint.WaitingFleet);
        }

        var laggards = Laggards(facts);
        return laggards.Count == 0
            ? Ask(facts, row, memory, now, options)
            : Turn(row, laggards[0], memory, now, options);
    }

    public static IReadOnlyList<string> Laggards(RollFacts facts)
    {
        var laggards = Peers(facts)
            .Where(peer => ReportOf(facts, peer) is { } report
                ? RollStates.Of(report.State, report.Version, report.SafeMode, facts.TargetVersion).IsLaggard
                : RollStates.NoReport.IsLaggard)
            .Select(peer => peer.ReplicaId)
            .ToList();
        if (facts.Own is not { } own || RollStates.Of(own.State, own.Version, own.SafeMode, facts.TargetVersion).IsLaggard)
        {
            laggards.Add(facts.SelfId);
        }

        return laggards;
    }

    public static bool CanComputeFaults(RollFacts facts) => facts.Row is not null && StatesRead(facts);

    public static IReadOnlyList<ReplicaTypeReport> PeerReports(RollFacts facts) =>
        Peers(facts).Select(peer => ReportOf(facts, peer)).OfType<ReplicaTypeReport>().ToList();

    internal static IEnumerable<RollCensusMember> Peers(RollFacts facts) =>
        (facts.Census ?? [])
        .Where(member => !string.Equals(member.ReplicaId, facts.SelfId, StringComparison.Ordinal))
        .OrderBy(member => member.ReplicaId, StringComparer.Ordinal);

    internal static ReplicaTypeReport? ReportOf(RollFacts facts, RollCensusMember member) =>
        facts.Reports is { } reports && reports.TryGetValue(member.ReplicaId, out var report) ? report : null;

    private static bool StatesRead(RollFacts facts) =>
        facts.Census is { } census && facts.CensusFault is null && !(facts.MultiReplica && census.Count == 0)
        && facts.Own is not null && facts.OwnFault is null
        && facts.Reports is not null && facts.ReportFault is null;

    private static string? Fault(RollFacts facts)
    {
        if (facts.PinCommitError is { } pin)
        {
            return $"the pin could not be committed: {pin}";
        }

        if (facts.Split is { IsReadFault: true } unread)
        {
            return $"the host builds could not be read: {unread.Description}";
        }

        if (facts.CensusFault is not null || facts.Census is null)
        {
            return $"the census could not be read: {facts.CensusFault ?? "it was not read"}";
        }

        if (facts.MultiReplica && facts.Census.Count == 0)
        {
            return "the census is empty on a multi-replica topology";
        }

        if (facts.OwnFault is not null || facts.Own is null)
        {
            return $"this replica's state could not be read: {facts.OwnFault ?? "it was not read"}";
        }

        if (facts.ReportFault is not null || facts.Reports is null)
        {
            return $"the reports could not be read: {facts.ReportFault ?? "they were not read"}";
        }

        return facts.FaultWrite.Kind == RollFaultWriteKind.Threw
            ? $"the faults at {facts.TargetVersion} could not be written: {facts.FaultWrite.Error}"
            : null;
    }

    private static RollStep.Working Halted(RollFacts facts, PluginRollRow row)
    {
        var replica = row.HaltedReplicaId ?? row.ReplicaId;
        var reason = row.HaltedReason ?? "did not finish its turn";
        var quoted = row.HaltedFaults.Values.Any(f =>
            f.ReplicaId == replica && reason.EndsWith(f.Reason, StringComparison.Ordinal));
        var more = row.HaltedFaults.Count - (quoted ? 1 : 0);
        var extra = more switch
        {
            0 => "",
            1 => $"; and 1 more fault at {facts.TargetVersion}",
            _ => $"; and {more} more faults at {facts.TargetVersion}",
        };
        var hint = RefusedReplicas(row).Count > 0 ? RollFixHint.HaltedBuildRefused
            : !row.Released && !row.Live ? RollFixHint.HaltedDidNotFinish
            : row.HaltedFaults.Keys.Any(row.Acknowledged.ContainsKey) ? RollFixHint.HaltedRepeatingFault
            : RollFixHint.Halted;
        return new RollStep.Working(
            $"halted: {replica} {reason}{extra}; halt {row.ShownHaltId}", new RollLag(replica, row.ShownHaltId, hint));
    }

    private static List<string> RefusedReplicas(PluginRollRow row) =>
        row.HaltedFaults.Values
            .Where(f => PooledTypeVerification.RefusesTheBuild(CodeOf(f.Reason)))
            .Select(f => f.ReplicaId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    private static string CodeOf(string reason) => reason.Split(':', 2)[0];

    private static RollStep Ask(
        RollFacts facts, PluginRollRow row, RollMemory.Entry memory, DateTimeOffset now, PluginRollOptions options)
    {
        var unrecorded = RollFaults.Unacknowledged(
            facts.TargetVersion, PeerReports(facts), facts.Own!, facts.SelfId, facts.SelfIncarnation, row.Acknowledged);
        if (unrecorded.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Value).FirstOrDefault() is { } fault)
        {
            return Wait(
                $"a fault at {facts.TargetVersion} is not recorded yet: {fault.ReplicaId} {fault.Reason}; deciding again",
                fault.ReplicaId);
        }

        var unanswered = Peers(facts)
            .Where(peer => !memory.AskMarks.TryGetValue((peer.ReplicaId, peer.Incarnation), out var mark)
                           || ReportOf(facts, peer) is not { } report || report.Sequence <= mark)
            .Select(peer => peer.ReplicaId)
            .ToList();
        if (memory.LastNudge is not null && unanswered.Count == 0)
        {
            return new RollStep.Done();
        }

        var nudge = memory.LastNudge is not { } last || now - last >= options.NudgeRetry;
        var detail = unanswered.Count == 0
            ? "asking the fleet for fresh reports"
            : $"waiting for fresh reports from {string.Join(", ", unanswered)}";
        return new RollStep.Working(detail, Waiting(unanswered.FirstOrDefault()), Nudge: nudge);
    }

    private static RollStep.Working Turn(
        PluginRollRow row, string head, RollMemory.Entry memory, DateTimeOffset now, PluginRollOptions options)
    {
        var didNotRun = row.ReplicaId == head && row.Outcome == TurnOutcomeFunction.Wire(TurnOutcome.DidNotRun);
        var send = (!memory.LastSent.TryGetValue(head, out var last) || now - last >= options.NudgeRetry)
                   && !(didNotRun && (row.SinceRelease ?? TimeSpan.Zero) < options.NudgeRetry);
        string detail;
        var hint = RollFixHint.Waiting;
        if (didNotRun)
        {
            detail = $"{head} did not run its turn: {row.OutcomeReason}";
            hint = RollFixHint.WaitingDidNotRun;
        }
        else if (memory.FirstSent.TryGetValue(head, out var first) && now - first >= options.TurnBudget)
        {
            detail = $"{head} has not started its turn";
            hint = RollFixHint.WaitingNotStarted;
        }
        else
        {
            detail = $"waiting for {head}";
        }

        return new RollStep.Working(detail, Waiting(head, hint), send ? head : null);
    }

    private static string GiveUpDetail(RollFacts facts, PluginRollRow row)
    {
        var at = row.GivenUpAtUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "an unknown time";
        var where = row.Halted
            ? $"halted: {row.HaltedReplicaId ?? row.ReplicaId} {row.HaltedReason ?? "did not finish its turn"}"
            : row.ReplicaId is null
                ? "before its first turn"
                : $"after {row.ReplicaId}'s turn, which ended {row.Outcome ?? "unfinished"}";
        var pin = facts.PinCommitError is null
            ? $"pin: committed at {facts.TargetVersion}"
            : $"pin: not committed: {facts.PinCommitError}";
        var refused = RefusedReplicas(row);
        return refused.Count > 0
            ? $"given up by {row.GivenUpBy} at {at}: {where}; {pin}; {RefusedBuild(facts, refused)}"
            : $"given up by {row.GivenUpBy} at {at}: {where}; {pin}; the fleet is mixed — {Reporting(facts)}";
    }

    private static string RefusedBuild(RollFacts facts, List<string> refused)
    {
        var target = facts.TargetVersion;
        var others = facts.PinCommitError is null
            ? "every other replica refuses it as soon as its catch-up reaches it"
            : "the others still run the version before it";
        return $"the pool refuses the build of {target}, so no replica runs {target}: replicas {string.Join(", ", refused)} "
               + $"refused it and keep the code they had loaded, and {others}; install the version the type had before {target}";
    }

    private static string Reporting(RollFacts facts)
    {
        var target = facts.TargetVersion;
        if (facts.Split is not null || !StatesRead(facts))
        {
            return $"which replicas run {target} could not be read";
        }

        var atTarget = Peers(facts)
            .Where(peer => ReportOf(facts, peer) is { } r && RunsTarget(r.State, r.Version, r.SafeMode, target))
            .Select(peer => peer.ReplicaId)
            .ToList();
        if (facts.Own is { } own && RunsTarget(own.State, own.Version, own.SafeMode, target))
        {
            atTarget.Add(facts.SelfId);
        }

        var who = atTarget.Count == 0 ? $"no replica reports {target}" : $"replicas {string.Join(", ", atTarget)} report {target}";
        return facts.PinCommitError is null
            ? $"{who}, the others move to {target} within minutes"
            : $"{who}, the others still run the version before it";
    }

    private static bool RunsTarget(ReplicaTypeState state, string? version, SafeModeCause safeMode, string target) =>
        safeMode == SafeModeCause.Off && !RollStates.Of(state, version, safeMode, target).IsLaggard;

    private static RollStep.Working Wait(string detail, string? replica = null, RollFixHint hint = RollFixHint.Waiting) =>
        new(detail, Waiting(replica, hint));

    private static RollLag Waiting(string? replica, RollFixHint hint = RollFixHint.Waiting) => new(replica, null, hint);
}
