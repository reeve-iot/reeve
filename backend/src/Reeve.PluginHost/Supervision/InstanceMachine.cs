using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal enum OperatorGoal
{
    Started,
    Reloaded,
}

internal abstract record Verdict
{
    private Verdict()
    {
    }

    public sealed record Pending : Verdict;

    public sealed record Answered(OperatorAnswer Answer) : Verdict;
}

internal static class InstanceMachine
{
    private static readonly TimeSpan RefusalRetry = TimeSpan.FromMinutes(5);

    private static readonly IReadOnlyList<InstanceEffect> NoEffects = [];

    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public static InstanceStep Transition(InstanceEntry? entry, InstanceEvent @event, DateTimeOffset now) =>
        WithoutSpentSweep(Next(entry, @event, now));

    private static InstanceStep Next(InstanceEntry? entry, InstanceEvent @event, DateTimeOffset now) => @event switch
    {
        InstanceEvent.Desire desire => Reconcile(Desired(entry, desire.Build), now, sweep: true),
        InstanceEvent.Sweep => Known(entry, current => Reconcile(current with { SweepKept = IsInFlight(current.Phase) }, now, sweep: true)),
        InstanceEvent.Dismiss => Known(entry, current => Reconcile(current with { Want = Want.Unwanted }, now, sweep: true)),
        InstanceEvent.OperatorStart => Known(entry, current => Reconcile(current with { Want = Want.Wanted, Phase = Cleared(current.Phase) }, now, sweep: false)),
        InstanceEvent.OperatorReload => Known(entry, Reload),
        InstanceEvent.Moved moved => Known(entry, current => Moved(current, moved.Incarnation)),
        InstanceEvent.Ended ended => Known(entry, current => Ended(current, ended, now)),
        InstanceEvent.StartSettled settled => Known(entry, current => WithEarlyEnd(StartSettled(current with { EarlyEnd = null }, settled.Result, now), current.EarlyEnd, now)),
        InstanceEvent.StopSettled settled => Known(entry, current => StopSettled(current, settled.Failure, now)),
        _ => throw new InvalidOperationException($"The instance event {@event.GetType().Name} is not a known case."),
    };

    public static OperatorAnswer.Refused? Refusal(Guid instanceId, InstanceEntry? entry, InstanceOperation operation) => operation switch
    {
        InstanceOperation.Start => entry is { Want: not Want.Unwanted } ? null : NotEnabled(instanceId, "starting it"),
        InstanceOperation.Reload => entry switch
        {
            { Want: not Want.Unwanted, Phase: InstancePhase.Running or InstancePhase.Reloading or InstancePhase.Confirming } => null,
            { Want: not Want.Unwanted } => new OperatorAnswer.Refused(
                OperatorCodes.NotRunning,
                $"Plugin instance '{instanceId}' is not running. Check its health for the reason."),
            _ => NotEnabled(instanceId, "attempting reload"),
        },
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static InstanceEvent EventOf(InstanceOperation operation) => operation switch
    {
        InstanceOperation.Start => new InstanceEvent.OperatorStart(),
        InstanceOperation.Reload => new InstanceEvent.OperatorReload(),
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static OperatorGoal GoalOf(InstanceOperation operation) => operation switch
    {
        InstanceOperation.Start => OperatorGoal.Started,
        InstanceOperation.Reload => OperatorGoal.Reloaded,
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static Verdict Judge(Guid instanceId, OperatorGoal goal, InstanceEntry? entry) => (goal, entry?.Phase) switch
    {
        (_, InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping or InstancePhase.Confirming) => new Verdict.Pending(),
        (_, InstancePhase.Running) => Answer(new OperatorAnswer.Accepted()),
        (_, InstancePhase.BackingOff backingOff) => Answer(Refused(backingOff.Fault)),
        (_, InstancePhase.Refused refused) => Answer(Refused(refused.Fault)),
        (_, InstancePhase.Unknown unknown) => Answer(Refused(unknown.Fault)),
        (OperatorGoal.Started, _) => Answer(new OperatorAnswer.Refused(OperatorCodes.NotRunning, $"Plugin instance '{instanceId}' was stopped before it started.")),
        (OperatorGoal.Reloaded, _) => Answer(new OperatorAnswer.Refused(
            OperatorCodes.NotRunning,
            $"Plugin instance '{instanceId}' was disabled or removed before it could be reloaded; nothing was reloaded.")),
        _ => throw new InvalidOperationException($"The operator goal {goal} is not a known case."),
    };

    public static InstanceState Observe(InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.Absent => new InstanceState.Stopped(),
        InstancePhase.Starting or InstancePhase.Reloading => new InstanceState.Starting(),
        InstancePhase.Running running => running.Observed,
        InstancePhase.Confirming { Moved: true } => new InstanceState.Starting(),
        InstancePhase.Confirming confirming => confirming.Previous.Observed,
        InstancePhase.BackingOff backingOff => new InstanceState.Failed(backingOff.Fault),
        InstancePhase.Refused refused => new InstanceState.Failed(refused.Fault),
        InstancePhase.Stopping => new InstanceState.Stopping(),
        InstancePhase.Unknown unknown => new InstanceState.Failed(unknown.Fault),
        _ => throw new InvalidOperationException($"The instance phase {entry.Phase.GetType().Name} is not a known case."),
    };

    public static StartFailures? FailuresOf(InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.BackingOff backingOff => FailuresOf(backingOff),
        InstancePhase.Unknown { After: InstancePhase.BackingOff backingOff } => FailuresOf(backingOff),
        InstancePhase.Stopping { After: InstancePhase.BackingOff backingOff } => FailuresOf(backingOff),
        InstancePhase.Starting { Attempts: > 0 } starting => new StartFailures(starting.Attempts, null),
        _ => null,
    };

    public static long IncarnationOf(InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.Running running => running.Observed.Incarnation,
        InstancePhase.Confirming { Moved: false } confirming => confirming.Previous.Observed.Incarnation,
        _ => 0,
    };

    public static InstancePhase InterruptedStart(int attempts, InstanceBuild on, DateTimeOffset now)
    {
        var fault = new Fault(InstanceFaults.LifecycleUnconfirmed, "The pool supervisor ended during the start of the instance.", NoData);
        var backingOff = NextBackOff(attempts, on, fault, now);
        return backingOff.RetryAt <= now ? backingOff : new InstancePhase.Unknown(fault, backingOff);
    }

    private static StartFailures FailuresOf(InstancePhase.BackingOff backingOff) => new(backingOff.Attempts, backingOff.RetryAt);

    private static InstanceStep Reconcile(InstanceEntry entry, DateTimeOffset now, bool sweep) => entry.Phase switch
    {
        InstancePhase.Absent => WhenAbsent(entry),
        var phase when IsInFlight(phase) => Keep(entry),
        InstancePhase.Running running => WhenRunning(entry, running, sweep),
        InstancePhase.BackingOff backingOff => WhenBackingOff(entry, backingOff, now, sweep),
        InstancePhase.Refused refused => WhenRefused(entry, refused, now, sweep),
        InstancePhase.Unknown => sweep ? Halt(entry) : Keep(entry),
        _ => throw new InvalidOperationException($"The instance phase {entry.Phase.GetType().Name} is not a known case."),
    };

    private static InstanceStep WhenAbsent(InstanceEntry entry) => entry.Want switch
    {
        Want.Wanted => Begin(entry, 0),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenRunning(InstanceEntry entry, InstancePhase.Running running, bool sweep) => entry.Want switch
    {
        Want.Wanted when running.Observed.LoadedBuild != entry.Build => Restart(entry),
        Want.Wanted => sweep ? Confirm(entry, running) : Keep(entry),
        Want.Unwanted => Halt(entry),
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenBackingOff(InstanceEntry entry, InstancePhase.BackingOff backingOff, DateTimeOffset now, bool sweep) => entry.Want switch
    {
        Want.Wanted when entry.Build != backingOff.FailedOn => Begin(entry, 0),
        Want.Wanted => sweep && backingOff.RetryAt <= now ? Begin(entry, backingOff.Attempts) : Keep(entry),
        Want.Unwanted => Halt(entry),
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenRefused(InstanceEntry entry, InstancePhase.Refused refused, DateTimeOffset now, bool sweep) => entry.Want switch
    {
        Want.Wanted => entry.Build != refused.OnBuild || (sweep && refused.RetryAt <= now) ? Begin(entry, 0) : Keep(entry),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep StartSettled(InstanceEntry entry, InstanceState result, DateTimeOffset now) => entry.Phase switch
    {
        InstancePhase.Starting starting => Settle(entry, starting.On, starting.Attempts, false, starting.Attempts > 0 ? new Recovery(starting.Attempts, now) : null, result, now),
        InstancePhase.Reloading reloading => Settle(entry, reloading.On, 0, false, null, result, now),
        InstancePhase.Confirming { Moved: true, ReloadAfter: false } confirming when entry.Want == Want.Wanted && result is InstanceState.Running same && same.Incarnation == confirming.Previous.Observed.Incarnation => BeginMoved(entry),
        InstancePhase.Confirming confirming => Settle(entry, confirming.Previous.Observed.LoadedBuild, 0, confirming.ReloadAfter, RecoveryAfter(confirming.Previous, result, now), result, now),
        _ => Keep(entry),
    };

    private static InstanceStep Settle(InstanceEntry entry, InstanceBuild started, int attempts, bool reloadAfter, Recovery? recovery, InstanceState result, DateTimeOffset now) => result switch
    {
        InstanceState.Running running when reloadAfter && entry.Want == Want.Wanted => Restart(entry with { Phase = new InstancePhase.Running(running) }),
        InstanceState.Running running => Reconcile(entry with { Phase = new InstancePhase.Running(running, recovery) }, now, sweep: false),
        InstanceState.Failed failed => Failed(entry with { Phase = Failure(started, attempts, failed.Fault, now) }, now),
        _ => Failed(entry with { Phase = Failure(started, attempts, Unexpected(result), now) }, now),
    };

    private static Recovery? RecoveryAfter(InstancePhase.Running previous, InstanceState result, DateTimeOffset now) =>
        result is InstanceState.Running running && running.Incarnation != previous.Observed.Incarnation && previous.Recovery is { } recovery
            ? recovery with { Since = now }
            : previous.Recovery;

    private static InstanceStep Ended(InstanceEntry entry, InstanceEvent.Ended ended, DateTimeOffset now) => entry.Phase switch
    {
        InstancePhase.Running running when running.Observed.Incarnation == ended.Incarnation => EndedRunning(entry, running, ended.Fault, now),
        InstancePhase.Confirming confirming when confirming.Previous.Observed.Incarnation == ended.Incarnation => EndedRunning(entry, confirming.Previous, ended.Fault, now),
        InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Confirming => Keep(entry with { EarlyEnd = ended }),
        _ => Keep(entry),
    };

    private static InstanceStep EndedRunning(InstanceEntry entry, InstancePhase.Running running, Fault fault, DateTimeOffset now)
    {
        var failures = running.Recovery is { } recovery && now - recovery.Since < StartBackoff.ForgivenAfter ? recovery.Failures : 0;
        return Reconcile(entry with { Phase = NextBackOff(failures, running.Observed.LoadedBuild, fault, now) }, now, sweep: false);
    }

    private static InstanceStep WithEarlyEnd(InstanceStep step, InstanceEvent.Ended? early, DateTimeOffset now) =>
        early is not null && step.Entry is { Phase: InstancePhase.Running } entry ? Ended(entry, early, now) : step;

    private static InstanceStep Failed(InstanceEntry entry, DateTimeOffset now) =>
        Reconcile(entry, now, sweep: entry.Phase is InstancePhase.Unknown unknown && IsDue(unknown.After, now));

    private static bool IsDue(InstancePhase phase, DateTimeOffset now) => phase is InstancePhase.BackingOff backingOff && backingOff.RetryAt <= now && backingOff.Fault.Code == InstanceFaults.LifecycleUnconfirmed;

    private static InstanceStep StopSettled(InstanceEntry entry, Fault? failure, DateTimeOffset now) => (entry.Phase, failure) switch
    {
        (InstancePhase.Stopping stopping, null) => Reconcile(entry with { Phase = stopping.After }, now, sweep: IsDue(stopping.After, now)),
        (InstancePhase.Stopping stopping, { } fault) => StopFailed(entry with { Phase = new InstancePhase.Unknown(fault, stopping.After) }),
        _ => Keep(entry),
    };

    private static InstanceStep StopFailed(InstanceEntry entry) => entry.SweepKept ? Halt(entry with { SweepKept = false }) : Keep(entry);

    private static bool IsInFlight(InstancePhase phase) =>
        phase is InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping or InstancePhase.Confirming;

    private static InstanceStep WithoutSpentSweep(InstanceStep step) =>
        step.Entry is { SweepKept: true } entry && !IsInFlight(entry.Phase) ? step with { Entry = entry with { SweepKept = false } } : step;

    private static InstanceStep Moved(InstanceEntry entry, long incarnation) => (entry.Want, entry.Phase) switch
    {
        (Want.Wanted, InstancePhase.Running running) when running.Observed.Incarnation == incarnation => BeginMoved(entry),
        (Want.Wanted, InstancePhase.Confirming confirming) when confirming.Previous.Observed.Incarnation == incarnation => Keep(entry with { Phase = confirming with { Moved = true } }),
        _ => Keep(entry),
    };

    private static InstanceStep BeginMoved(InstanceEntry entry) =>
        new(entry with { Phase = new InstancePhase.Starting(0, entry.Build, Moved: true), SweepKept = false }, [new InstanceEffect.Start(entry.Build)]);

    private static InstanceStep Reload(InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.Running => Restart(entry),
        InstancePhase.Confirming confirming => Keep(entry with { Phase = confirming with { ReloadAfter = true } }),
        _ => Keep(entry),
    };

    private static InstancePhase Failure(InstanceBuild build, int attempts, Fault fault, DateTimeOffset now)
    {
        if (InstanceFaults.IsRefusal(fault.Code))
        {
            return new InstancePhase.Refused(fault, build, now + RefusalRetry);
        }

        var backingOff = NextBackOff(attempts, build, fault, now);
        return InstanceFaults.IsUnknownOutcome(fault.Code) ? new InstancePhase.Unknown(fault, backingOff) : backingOff;
    }

    private static InstancePhase.BackingOff NextBackOff(int attempts, InstanceBuild failedOn, Fault fault, DateTimeOffset now) =>
        new(attempts + 1, now + StartBackoff.DelayAfter(attempts + 1, SupervisorTimings.EnsureInterval), failedOn, fault);

    private static Fault Unexpected(InstanceState result) =>
        new(InstanceFaults.StartFailed, $"The instance answered {result.GetType().Name} to a start.", NoData);

    private static InstanceEntry Desired(InstanceEntry? entry, InstanceBuild build) => entry switch
    {
        null => new InstanceEntry(Want.Wanted, build, new InstancePhase.Absent()),
        _ => entry with { Want = Want.Wanted, Build = build },
    };

    private static InstancePhase Cleared(InstancePhase phase) =>
        phase is InstancePhase.BackingOff or InstancePhase.Refused ? new InstancePhase.Absent() : phase;

    private static InstanceStep Known(InstanceEntry? entry, Func<InstanceEntry, InstanceStep> step) =>
        entry is null ? new InstanceStep(null, NoEffects) : step(entry);

    private static InstanceStep Keep(InstanceEntry entry) => new(entry, NoEffects);

    private static InstanceStep Begin(InstanceEntry entry, int attempts) =>
        new(entry with { Phase = new InstancePhase.Starting(attempts, entry.Build), SweepKept = false }, [new InstanceEffect.Start(entry.Build)]);

    private static InstanceStep Confirm(InstanceEntry entry, InstancePhase.Running running) =>
        new(entry with { Phase = new InstancePhase.Confirming(running) }, [new InstanceEffect.Start(entry.Build)]);

    private static InstanceStep Restart(InstanceEntry entry) =>
        new(entry with { Phase = new InstancePhase.Reloading(entry.Build) }, [new InstanceEffect.Reload(entry.Build)]);

    private static InstanceStep Halt(InstanceEntry entry) =>
        new(entry with { Phase = new InstancePhase.Stopping(AfterStop(entry)) }, [new InstanceEffect.Stop()]);

    private static InstancePhase AfterStop(InstanceEntry entry) => entry switch
    {
        { Want: Want.Wanted, Phase: InstancePhase.Unknown unknown } => unknown.After,
        _ => new InstancePhase.Absent(),
    };

    private static InstanceStep Drop => new(null, NoEffects);

    private static OperatorAnswer.Refused Refused(Fault fault) => new(fault.Code, fault.Message);

    private static Verdict Answer(OperatorAnswer answer) => new Verdict.Answered(answer);

    private static OperatorAnswer.Refused NotEnabled(Guid instanceId, string action) =>
        new(OperatorCodes.NotEnabled, $"Plugin instance '{instanceId}' is not enabled. Enable it before {action}.");

    private static InvalidOperationException UnknownWant(Want want) => new($"The want {want} is not a known case.");
}
