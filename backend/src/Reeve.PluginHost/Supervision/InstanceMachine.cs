using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal enum OperatorGoal
{
    Stopped,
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
    private static readonly IReadOnlyList<InstanceEffect> NoEffects = [];

    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public static InstanceStep Transition(InstanceEntry? entry, InstanceEvent @event, DateTimeOffset now) => @event switch
    {
        InstanceEvent.Desire desire => Reconcile(Desired(entry, desire.Build, desire.Generation), now, sweep: true),
        InstanceEvent.Sweep => Known(entry, current => Reconcile(current, now, sweep: true)),
        InstanceEvent.Dismiss => Known(entry, current => Reconcile(current with { Want = Want.Unwanted }, now, sweep: true)),
        InstanceEvent.OperatorStop stop => Known(entry, current => Reconcile(Held(current, stop.Generation), now, sweep: true)),
        InstanceEvent.OperatorStart => Known(entry, current => Reconcile(current with { Want = Want.Wanted, Phase = Cleared(current.Phase) }, now, sweep: false)),
        InstanceEvent.OperatorReload => Known(entry, Reload),
        InstanceEvent.StartSettled settled => Known(entry, current => StartSettled(current, settled.Result, now)),
        InstanceEvent.StopSettled settled => Known(entry, current => StopSettled(current, settled.Failure, now)),
        _ => throw new InvalidOperationException($"The instance event {@event.GetType().Name} is not a known case."),
    };

    public static OperatorAnswer.Refused? Refusal(Guid instanceId, InstanceEntry? entry, InstanceOperation operation) => operation switch
    {
        InstanceOperation.Stop => null,
        InstanceOperation.Start => entry is { Want: not Want.Unwanted } ? null : NotEnabled(instanceId, "starting it"),
        InstanceOperation.Reload => entry switch
        {
            { Want: not Want.Unwanted, Phase: InstancePhase.Running or InstancePhase.Reloading } => null,
            { Want: not Want.Unwanted, Phase: InstancePhase.Confirming } => new OperatorAnswer.Refused(
                OperatorCodes.Busy,
                $"Plugin instance '{instanceId}' is verifying that it runs. Try the reload again in a moment."),
            { Want: not Want.Unwanted } => new OperatorAnswer.Refused(
                OperatorCodes.NotRunning,
                $"Plugin instance '{instanceId}' is not running. Check its health for the reason."),
            _ => NotEnabled(instanceId, "attempting reload"),
        },
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static InstanceEvent EventOf(InstanceOperation operation, long generation) => operation switch
    {
        InstanceOperation.Stop => new InstanceEvent.OperatorStop(generation),
        InstanceOperation.Start => new InstanceEvent.OperatorStart(),
        InstanceOperation.Reload => new InstanceEvent.OperatorReload(),
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static OperatorGoal GoalOf(InstanceOperation operation) => operation switch
    {
        InstanceOperation.Stop => OperatorGoal.Stopped,
        InstanceOperation.Start => OperatorGoal.Started,
        InstanceOperation.Reload => OperatorGoal.Reloaded,
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static Verdict Judge(Guid instanceId, OperatorGoal goal, InstanceEntry? entry) => (goal, entry?.Phase) switch
    {
        (_, InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping) => new Verdict.Pending(),
        (OperatorGoal.Stopped, InstancePhase.Confirming) => new Verdict.Pending(),
        (OperatorGoal.Stopped, InstancePhase.Unknown unknown) => Answer(Refused(unknown.Fault)),
        (OperatorGoal.Stopped, _) => Answer(new OperatorAnswer.Accepted()),
        (_, InstancePhase.Running or InstancePhase.Confirming) => Answer(new OperatorAnswer.Accepted()),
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
        InstancePhase.Confirming confirming => confirming.Previous.Observed,
        InstancePhase.BackingOff backingOff => new InstanceState.Failed(backingOff.Fault),
        InstancePhase.Refused refused => new InstanceState.Failed(refused.Fault),
        InstancePhase.Stopping => new InstanceState.Stopping(),
        InstancePhase.Unknown unknown => new InstanceState.Failed(unknown.Fault),
        _ => throw new InvalidOperationException($"The instance phase {entry.Phase.GetType().Name} is not a known case."),
    };

    public static long IncarnationOf(InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.Running running => running.Incarnation,
        InstancePhase.Confirming confirming => confirming.Previous.Incarnation,
        _ => 0,
    };

    private static InstanceStep Reconcile(InstanceEntry entry, DateTimeOffset now, bool sweep) => entry.Phase switch
    {
        InstancePhase.Absent => WhenAbsent(entry),
        InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping or InstancePhase.Confirming => Keep(entry),
        InstancePhase.Running running => WhenRunning(entry, running, sweep),
        InstancePhase.BackingOff backingOff => WhenBackingOff(entry, backingOff, now, sweep),
        InstancePhase.Refused refused => WhenRefused(entry, refused),
        InstancePhase.Unknown => sweep ? Halt(entry) : Keep(entry),
        _ => throw new InvalidOperationException($"The instance phase {entry.Phase.GetType().Name} is not a known case."),
    };

    private static InstanceStep WhenAbsent(InstanceEntry entry) => entry.Want switch
    {
        Want.Wanted => Begin(entry, 0),
        Want.Held => Keep(entry),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenRunning(InstanceEntry entry, InstancePhase.Running running, bool sweep) => entry.Want switch
    {
        Want.Wanted when running.Observed.LoadedBuild != entry.Build => Restart(entry),
        Want.Wanted => sweep ? Confirm(entry, running) : Keep(entry),
        Want.Held or Want.Unwanted => Halt(entry),
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenBackingOff(InstanceEntry entry, InstancePhase.BackingOff backingOff, DateTimeOffset now, bool sweep) => entry.Want switch
    {
        Want.Wanted when entry.Build.ConfigurationVersion > backingOff.FailedOnVersion => Begin(entry, 0),
        Want.Wanted => sweep && backingOff.RetryAt <= now ? Begin(entry, backingOff.Attempts) : Keep(entry),
        Want.Held or Want.Unwanted => Halt(entry),
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenRefused(InstanceEntry entry, InstancePhase.Refused refused) => entry.Want switch
    {
        Want.Wanted => entry.Build != refused.OnBuild || entry.Generation > refused.At ? Begin(entry, 0) : Keep(entry),
        Want.Held => Keep(entry with { Phase = new InstancePhase.Absent() }),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep StartSettled(InstanceEntry entry, InstanceState result, DateTimeOffset now) => entry.Phase switch
    {
        InstancePhase.Starting starting => Settle(entry, starting.On, starting.At, starting.Attempts, null, result, now),
        InstancePhase.Reloading reloading => Settle(entry, reloading.On, reloading.At, 0, null, result, now),
        InstancePhase.Confirming confirming => Settle(entry, confirming.Previous.Observed.LoadedBuild, entry.Generation, 0, confirming.Previous, result, now),
        _ => Keep(entry),
    };

    private static InstanceStep Settle(InstanceEntry entry, InstanceBuild started, long at, int attempts, InstancePhase.Running? previous, InstanceState result, DateTimeOffset now) => result switch
    {
        InstanceState.Running running => Reconcile(entry with { Phase = new InstancePhase.Running(running, IncarnationAfter(previous, running, now)) }, now, sweep: false),
        InstanceState.Failed failed => Reconcile(entry with { Phase = Failure(started, at, attempts, failed.Fault, now) }, now, sweep: false),
        _ => Reconcile(entry with { Phase = Failure(started, at, attempts, Unexpected(result), now) }, now, sweep: false),
    };

    private static long IncarnationAfter(InstancePhase.Running? previous, InstanceState.Running running, DateTimeOffset now) =>
        previous is not null && previous.Observed == running ? previous.Incarnation : now.UtcTicks;

    private static InstanceStep StopSettled(InstanceEntry entry, Fault? failure, DateTimeOffset now) => (entry.Phase, failure) switch
    {
        (InstancePhase.Stopping stopping, null) => Reconcile(entry with { Phase = stopping.After }, now, sweep: false),
        (InstancePhase.Stopping stopping, { } fault) => Keep(entry with { Phase = new InstancePhase.Unknown(fault, stopping.After) }),
        _ => Keep(entry),
    };

    private static InstanceStep Reload(InstanceEntry entry) =>
        entry.Phase is InstancePhase.Running ? Restart(entry) : Keep(entry);

    private static InstancePhase Failure(InstanceBuild build, long at, int attempts, Fault fault, DateTimeOffset now)
    {
        if (InstanceFaults.IsRefusal(fault.Code))
        {
            return new InstancePhase.Refused(fault, build, at);
        }

        var backingOff = new InstancePhase.BackingOff(
            attempts + 1,
            now + StartBackoff.DelayAfter(attempts + 1, SupervisorTimings.EnsureInterval),
            build.ConfigurationVersion,
            fault);
        return InstanceFaults.IsUnknownOutcome(fault.Code) ? new InstancePhase.Unknown(fault, backingOff) : backingOff;
    }

    private static Fault Unexpected(InstanceState result) =>
        new(InstanceFaults.StartFailed, $"The instance answered {result.GetType().Name} to a start.", NoData);

    private static InstanceEntry Desired(InstanceEntry? entry, InstanceBuild build, long generation) => entry switch
    {
        null => new InstanceEntry(Want.Wanted, build, new InstancePhase.Absent(), generation),
        { Want: Want.Held } when generation <= entry.HeldAt => entry with { Build = build, Generation = generation },
        _ => entry with { Want = Want.Wanted, Build = build, Generation = generation },
    };

    private static InstanceEntry Held(InstanceEntry entry, long generation) =>
        entry with { Want = entry.Want == Want.Unwanted ? Want.Unwanted : Want.Held, HeldAt = Math.Max(entry.HeldAt, generation) };

    private static InstancePhase Cleared(InstancePhase phase) =>
        phase is InstancePhase.BackingOff or InstancePhase.Refused ? new InstancePhase.Absent() : phase;

    private static InstanceStep Known(InstanceEntry? entry, Func<InstanceEntry, InstanceStep> step) =>
        entry is null ? new InstanceStep(null, NoEffects) : step(entry);

    private static InstanceStep Keep(InstanceEntry entry) => new(entry, NoEffects);

    private static InstanceStep Begin(InstanceEntry entry, int attempts) =>
        new(entry with { Phase = new InstancePhase.Starting(attempts, entry.Build, entry.Generation) }, [new InstanceEffect.Start(entry.Build, entry.Generation)]);

    private static InstanceStep Confirm(InstanceEntry entry, InstancePhase.Running running) =>
        new(entry with { Phase = new InstancePhase.Confirming(running) }, [new InstanceEffect.Start(entry.Build, entry.Generation)]);

    private static InstanceStep Restart(InstanceEntry entry) =>
        new(entry with { Phase = new InstancePhase.Reloading(entry.Build, entry.Generation) }, [new InstanceEffect.Reload(entry.Build, entry.Generation)]);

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

internal static class OperatorCodes
{
    public const string NotEnabled = "instance_not_enabled";
    public const string NotRunning = "instance_not_running";
    public const string Busy = "instance_busy";
}
