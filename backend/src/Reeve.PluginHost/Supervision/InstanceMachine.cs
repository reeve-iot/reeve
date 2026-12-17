using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal enum OperatorGoal
{
    Stopped,
    Running,
}

internal static class InstanceMachine
{
    private static readonly IReadOnlyList<InstanceEffect> NoEffects = [];

    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public static InstanceStep Transition(InstanceEntry? entry, InstanceEvent @event, DateTimeOffset now) => @event switch
    {
        InstanceEvent.Desire desire => Reconcile(Desired(entry, desire.Build), now, sweep: true),
        InstanceEvent.Sweep => Known(entry, current => Reconcile(current, now, sweep: true)),
        InstanceEvent.Dismiss => Known(entry, current => Reconcile(current with { Want = Want.Unwanted }, now, sweep: true)),
        InstanceEvent.OperatorStop => Known(entry, current => Reconcile(current with { Want = Stopping(current.Want) }, now, sweep: false)),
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
            { Want: not Want.Unwanted } => new OperatorAnswer.Refused(
                OperatorCodes.NotRunning,
                $"Plugin instance '{instanceId}' is not running. Check its health for the reason."),
            _ => NotEnabled(instanceId, "attempting reload"),
        },
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static InstanceEvent EventOf(InstanceOperation operation) => operation switch
    {
        InstanceOperation.Stop => new InstanceEvent.OperatorStop(),
        InstanceOperation.Start => new InstanceEvent.OperatorStart(),
        InstanceOperation.Reload => new InstanceEvent.OperatorReload(),
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static OperatorGoal GoalOf(InstanceOperation operation) => operation switch
    {
        InstanceOperation.Stop => OperatorGoal.Stopped,
        InstanceOperation.Start or InstanceOperation.Reload => OperatorGoal.Running,
        _ => throw new InvalidOperationException($"The instance operation {operation.GetType().Name} is not a known case."),
    };

    public static OperatorAnswer? Judge(Guid instanceId, OperatorGoal goal, InstanceEntry? entry) => (goal, entry?.Phase) switch
    {
        (_, InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping) => null,
        (OperatorGoal.Stopped, InstancePhase.StopFailed failed) => Refused(failed.Fault),
        (OperatorGoal.Stopped, _) => new OperatorAnswer.Accepted(),
        (OperatorGoal.Running, InstancePhase.Running) => new OperatorAnswer.Accepted(),
        (OperatorGoal.Running, InstancePhase.BackingOff backingOff) => Refused(backingOff.Fault),
        (OperatorGoal.Running, InstancePhase.Refused refused) => Refused(refused.Fault),
        (OperatorGoal.Running, InstancePhase.StopFailed failed) => Refused(failed.Fault),
        (OperatorGoal.Running, _) => new OperatorAnswer.Refused(
            OperatorCodes.NotRunning,
            $"Plugin instance '{instanceId}' is not running. Enable it before attempting reload."),
        _ => throw new InvalidOperationException($"The operator goal {goal} is not a known case."),
    };

    public static InstanceState Observe(InstanceEntry entry) => entry.Phase switch
    {
        InstancePhase.Absent => new InstanceState.Stopped(),
        InstancePhase.Starting or InstancePhase.Reloading => new InstanceState.Starting(),
        InstancePhase.Running running => running.Observed,
        InstancePhase.BackingOff backingOff => new InstanceState.Failed(backingOff.Fault),
        InstancePhase.Refused refused => new InstanceState.Failed(refused.Fault),
        InstancePhase.Stopping => new InstanceState.Stopping(),
        InstancePhase.StopFailed failed => new InstanceState.Failed(failed.Fault),
        _ => throw new InvalidOperationException($"The instance phase {entry.Phase.GetType().Name} is not a known case."),
    };

    public static long IncarnationOf(InstanceEntry entry) => entry.Phase is InstancePhase.Running running ? running.Incarnation : 0;

    private static InstanceStep Reconcile(InstanceEntry entry, DateTimeOffset now, bool sweep) => entry.Phase switch
    {
        InstancePhase.Absent => WhenAbsent(entry),
        InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping => Keep(entry),
        InstancePhase.Running running => WhenRunning(entry, running),
        InstancePhase.BackingOff backingOff => WhenBackingOff(entry, backingOff, now, sweep),
        InstancePhase.Refused refused => WhenRefused(entry, refused),
        InstancePhase.StopFailed => sweep ? Halt(entry) : Keep(entry),
        _ => throw new InvalidOperationException($"The instance phase {entry.Phase.GetType().Name} is not a known case."),
    };

    private static InstanceStep WhenAbsent(InstanceEntry entry) => entry.Want switch
    {
        Want.Wanted => Begin(entry, 0),
        Want.Held => Keep(entry),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenRunning(InstanceEntry entry, InstancePhase.Running running) => entry.Want switch
    {
        Want.Wanted => running.Observed.LoadedBuild == entry.Build ? Keep(entry) : Restart(entry),
        Want.Held or Want.Unwanted => Halt(entry),
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenBackingOff(InstanceEntry entry, InstancePhase.BackingOff backingOff, DateTimeOffset now, bool sweep) => entry.Want switch
    {
        Want.Wanted => (sweep && backingOff.RetryAt <= now) || entry.Build.ConfigurationVersion > backingOff.FailedOnVersion
            ? Begin(entry, backingOff.Attempts)
            : Keep(entry),
        Want.Held => Keep(entry with { Phase = new InstancePhase.Absent() }),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep WhenRefused(InstanceEntry entry, InstancePhase.Refused refused) => entry.Want switch
    {
        Want.Wanted => entry.Build != refused.OnBuild ? Begin(entry, 0) : Keep(entry),
        Want.Held => Keep(entry with { Phase = new InstancePhase.Absent() }),
        Want.Unwanted => Drop,
        _ => throw UnknownWant(entry.Want),
    };

    private static InstanceStep StartSettled(InstanceEntry entry, InstanceState result, DateTimeOffset now) => entry.Phase switch
    {
        InstancePhase.Starting starting => Settle(entry, starting.On, starting.Attempts, result, now),
        InstancePhase.Reloading reloading => Settle(entry, reloading.On, 0, result, now),
        _ => Keep(entry),
    };

    private static InstanceStep Settle(InstanceEntry entry, InstanceBuild started, int attempts, InstanceState result, DateTimeOffset now) => result switch
    {
        InstanceState.Running running => Reconcile(entry with { Phase = new InstancePhase.Running(running, now.UtcTicks) }, now, sweep: false),
        InstanceState.Failed failed => Reconcile(entry with { Phase = Failure(started, attempts, failed.Fault, now) }, now, sweep: false),
        _ => Reconcile(entry with { Phase = Failure(started, attempts, Unexpected(result), now) }, now, sweep: false),
    };

    private static InstanceStep StopSettled(InstanceEntry entry, Fault? failure, DateTimeOffset now) => (entry.Phase, failure) switch
    {
        (InstancePhase.Stopping, null) => Reconcile(entry with { Phase = new InstancePhase.Absent() }, now, sweep: false),
        (InstancePhase.Stopping, { } fault) => Keep(entry with { Phase = new InstancePhase.StopFailed(fault) }),
        _ => Keep(entry),
    };

    private static InstanceStep Reload(InstanceEntry entry) =>
        entry.Phase is InstancePhase.Running ? Restart(entry) : Keep(entry);

    private static InstancePhase Failure(InstanceBuild build, int attempts, Fault fault, DateTimeOffset now) =>
        InstanceFaults.IsRefusal(fault.Code)
            ? new InstancePhase.Refused(fault, build)
            : new InstancePhase.BackingOff(
                attempts + 1,
                now + StartBackoff.DelayAfter(attempts + 1, SupervisorTimings.EnsureInterval),
                build.ConfigurationVersion,
                fault);

    private static Fault Unexpected(InstanceState result) =>
        new(InstanceFaults.StartFailed, $"The instance answered {result.GetType().Name} to a start.", NoData);

    private static InstanceEntry Desired(InstanceEntry? entry, InstanceBuild build) => entry switch
    {
        null => new InstanceEntry(Want.Wanted, build, new InstancePhase.Absent()),
        { Want: Want.Held } => entry with { Build = build },
        _ => entry with { Want = Want.Wanted, Build = build },
    };

    private static Want Stopping(Want current) => current == Want.Unwanted ? Want.Unwanted : Want.Held;

    private static InstancePhase Cleared(InstancePhase phase) =>
        phase is InstancePhase.BackingOff or InstancePhase.Refused ? new InstancePhase.Absent() : phase;

    private static InstanceStep Known(InstanceEntry? entry, Func<InstanceEntry, InstanceStep> step) =>
        entry is null ? new InstanceStep(null, NoEffects) : step(entry);

    private static InstanceStep Keep(InstanceEntry entry) => new(entry, NoEffects);

    private static InstanceStep Begin(InstanceEntry entry, int attempts) =>
        new(entry with { Phase = new InstancePhase.Starting(attempts, entry.Build) }, [new InstanceEffect.Start(entry.Build)]);

    private static InstanceStep Restart(InstanceEntry entry) =>
        new(entry with { Phase = new InstancePhase.Reloading(entry.Build) }, [new InstanceEffect.Reload(entry.Build)]);

    private static InstanceStep Halt(InstanceEntry entry) =>
        new(entry with { Phase = new InstancePhase.Stopping() }, [new InstanceEffect.Stop()]);

    private static InstanceStep Drop => new(null, NoEffects);

    private static OperatorAnswer.Refused Refused(Fault fault) => new(fault.Code, fault.Message);

    private static OperatorAnswer.Refused NotEnabled(Guid instanceId, string action) =>
        new(OperatorCodes.NotEnabled, $"Plugin instance '{instanceId}' is not enabled. Enable it before {action}.");

    private static InvalidOperationException UnknownWant(Want want) => new($"The want {want} is not a known case.");
}

internal static class OperatorCodes
{
    public const string NotEnabled = "instance_not_enabled";
    public const string NotRunning = "instance_not_running";
}
