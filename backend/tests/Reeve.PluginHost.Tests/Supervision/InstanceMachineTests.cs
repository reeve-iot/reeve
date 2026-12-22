using AwesomeAssertions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Supervision;
using Xunit;

namespace Reeve.PluginHost.Tests.Supervision;

public sealed class InstanceMachineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Unit = SupervisorTimings.EnsureInterval;
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();
    private static readonly InstanceBuild V1 = new("fixture.plugin", "sha-1", null, 1);
    private static readonly InstanceBuild V2 = new("fixture.plugin", "sha-1", null, 2);
    private static readonly InstanceBuild V3 = new("fixture.plugin", "sha-1", null, 3);
    private static readonly IReadOnlyList<string> Contracts = ["input"];
    private static readonly Fault Transient = new(InstanceFaults.StartFailed, "It broke.", NoData);
    private static readonly Fault Secrets = new(InstanceFaults.SecretsUnreadable, "The key ring cannot read them.", NoData);
    private static readonly Fault Unconfirmed = new(InstanceFaults.LifecycleUnconfirmed, "It was not confirmed.", NoData);
    private static readonly Fault Overrun = new(InstanceFaults.LifecycleTimeout, "It overran.", NoData);
    private static readonly Fault Refusal = new(InstanceFaults.NotStartable, "It is not startable.", NoData);

    private sealed record Case(string Name, InstanceEntry? Before, InstanceEvent Event, InstanceEntry? After, params InstanceEffect[] Effects)
    {
        public override string ToString() => Name;
    }

    private static readonly IReadOnlyList<Case> Rows =
    [
        new("a first desire starts the instance", null, new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Starting()), Start(V1)),
        new("a desire of an absent instance starts it", Entry(Want.Wanted, V1, Absent()), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Starting()), Start(V1)),
        new("a desire during a start only records the build", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.Desire(V2, 1), Entry(Want.Wanted, V2, Starting())),
        new("a desire of the loaded build confirms that it still runs", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Confirming(V1)), Start(V1)),
        new("a desire of another build reloads", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.Desire(V2, 1), Entry(Want.Wanted, V2, Reloading(V2)), Reload(V2)),
        new("a desire during a reload only records the build", Entry(Want.Wanted, V2, Reloading(V2)), new InstanceEvent.Desire(V3, 1), Entry(Want.Wanted, V3, Reloading(V2))),
        new("a desire during a stop only records the want", Entry(Want.Unwanted, V1, Stopping()), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Stopping())),
        new("a desire of a held instance keeps it held", Entry(Want.Held, V1, Absent(), 1, 1), new InstanceEvent.Desire(V2, 1), Entry(Want.Held, V2, Absent(), 1, 1)),
        new("a back-off that is not due waits", Entry(Want.Wanted, V1, BackingOff(1, T0 + Unit, 1)), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, BackingOff(1, T0 + Unit, 1))),
        new("a back-off that is due starts again", Entry(Want.Wanted, V1, BackingOff(1, T0, 1)), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Starting(1)), Start(V1)),
        new("a newer configuration ends a back-off at once", Entry(Want.Wanted, V1, BackingOff(3, T0 + Unit, 1)), new InstanceEvent.Desire(V2, 1), Entry(Want.Wanted, V2, Starting(0, V2)), Start(V2)),
        new("a refusal stands for the same build", Entry(Want.Wanted, V1, Refused(V1)), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Refused(V1))),
        new("a refusal ends with another build", Entry(Want.Wanted, V1, Refused(V1)), new InstanceEvent.Desire(V2, 1), Entry(Want.Wanted, V2, Starting(0, V2)), Start(V2)),
        new("a desire retries a stop that failed", Entry(Want.Wanted, V1, Unknown(Transient)), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Stopping()), new InstanceEffect.Stop()),

        new("a dismissal of a running instance stops it", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.Dismiss(), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),
        new("a dismissal of an absent instance forgets it", Entry(Want.Wanted, V1, Absent()), new InstanceEvent.Dismiss(), null),
        new("a dismissal of a backing-off instance stops it before it forgets it", Entry(Want.Wanted, V1, BackingOff(2, T0 + Unit, 1)), new InstanceEvent.Dismiss(), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),
        new("a dismissal of a refused instance forgets it", Entry(Want.Wanted, V1, Refused(V1)), new InstanceEvent.Dismiss(), null),
        new("a dismissal during a start waits for the start", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.Dismiss(), Entry(Want.Unwanted, V1, Starting())),
        new("a dismissal during a reload waits for the reload", Entry(Want.Wanted, V1, Reloading()), new InstanceEvent.Dismiss(), Entry(Want.Unwanted, V1, Reloading())),
        new("a dismissal retries a stop that failed", Entry(Want.Unwanted, V1, Unknown(Transient)), new InstanceEvent.Dismiss(), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),

        new("an operator stop during a moved start holds the instance until the start settles", Entry(Want.Wanted, V1, MovedStarting()), new InstanceEvent.OperatorStop(1), Entry(Want.Held, V1, MovedStarting(), heldAt: 1)),
        new("a desire of another build during a moved start is kept", Entry(Want.Wanted, V1, MovedStarting()), new InstanceEvent.Desire(V2, 1), Entry(Want.Wanted, V2, MovedStarting())),
        new("a moved start that settles on an older build reloads", Entry(Want.Wanted, V2, MovedStarting()), new InstanceEvent.StartSettled(RunningState(V1)), Entry(Want.Wanted, V2, Reloading(V2)), Reload(V2)),
        new("a move of an outdated incarnation does nothing", Entry(Want.Wanted, V1, Running(V1, 2)), new InstanceEvent.Moved(1), Entry(Want.Wanted, V1, Running(V1, 2))),

        new("a start that settles running runs", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.StartSettled(RunningState(V1)), Entry(Want.Wanted, V1, Running(V1))),
        new("a first failed start backs off for nothing", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V1, BackingOff(1, T0, 1))),
        new("a second failed start backs off one interval", Entry(Want.Wanted, V1, Starting(1)), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V1, BackingOff(2, T0 + Unit, 1))),
        new("a third failed start backs off three intervals", Entry(Want.Wanted, V1, Starting(2)), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V1, BackingOff(3, T0 + (3 * Unit), 1))),
        new("a long streak of failures backs off at the cap", Entry(Want.Wanted, V1, Starting(30)), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V1, BackingOff(31, T0 + StartBackoff.Cap, 1))),
        new("a refused start stands", Entry(Want.Wanted, V1, Starting(4)), new InstanceEvent.StartSettled(Failed(Refusal)), Entry(Want.Wanted, V1, Refused(V1))),
        new("a start that outlived its want stops", Entry(Want.Unwanted, V1, Starting()), new InstanceEvent.StartSettled(RunningState(V1)), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),
        new("a failed start that outlived its want is stopped before it is forgotten", Entry(Want.Unwanted, V1, Starting()), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),
        new("a start that settles on an older build reloads", Entry(Want.Wanted, V2, Starting()), new InstanceEvent.StartSettled(RunningState(V1)), Entry(Want.Wanted, V2, Reloading(V2)), Reload(V2)),
        new("a failed start of an older build starts again at once", Entry(Want.Wanted, V2, Starting()), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V2, Starting(0, V2)), Start(V2)),
        new("a reload that settles runs", Entry(Want.Wanted, V2, Reloading(V2)), new InstanceEvent.StartSettled(RunningState(V2)), Entry(Want.Wanted, V2, Running(V2))),
        new("a failed reload backs off", Entry(Want.Wanted, V2, Reloading(V2)), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V2, BackingOff(1, T0, 2))),
        new("a settle that no flight awaits changes nothing", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V1, Running(V1))),
        new("a settle of an unknown instance changes nothing", null, new InstanceEvent.StartSettled(RunningState(V1)), null),

        new("a stop that settles forgets an unwanted instance", Entry(Want.Unwanted, V1, Stopping()), new InstanceEvent.StopSettled(null), null),
        new("a stop that settles starts a wanted instance", Entry(Want.Wanted, V1, Stopping()), new InstanceEvent.StopSettled(null), Entry(Want.Wanted, V1, Starting()), Start(V1)),
        new("a stop that settles leaves a held instance absent", Entry(Want.Held, V1, Stopping()), new InstanceEvent.StopSettled(null), Entry(Want.Held, V1, Absent())),
        new("a stop that fails waits for the next sweep", Entry(Want.Unwanted, V1, Stopping()), new InstanceEvent.StopSettled(Transient), Entry(Want.Unwanted, V1, Unknown(Transient))),
        new("a stop that settles on a running instance changes nothing", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.StopSettled(null), Entry(Want.Wanted, V1, Running(V1))),

        new("a sweep starts a due back-off", Entry(Want.Wanted, V1, BackingOff(2, T0, 1)), new InstanceEvent.Sweep(), Entry(Want.Wanted, V1, Starting(2)), Start(V1)),
        new("a sweep keeps a back-off that is not due", Entry(Want.Wanted, V1, BackingOff(2, T0 + Unit, 1)), new InstanceEvent.Sweep(), Entry(Want.Wanted, V1, BackingOff(2, T0 + Unit, 1))),
        new("a sweep retries a stop that failed", Entry(Want.Held, V1, Unknown(Transient)), new InstanceEvent.Sweep(), Entry(Want.Held, V1, Stopping()), new InstanceEffect.Stop()),
        new("a sweep reloads a running instance of another build", Entry(Want.Wanted, V2, Running(V1)), new InstanceEvent.Sweep(), Entry(Want.Wanted, V2, Reloading(V2)), Reload(V2)),
        new("a sweep of an unknown instance does nothing", null, new InstanceEvent.Sweep(), null),

        new("an operator stop holds and stops a running instance", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.OperatorStop(1), Entry(Want.Held, V1, Stopping(), heldAt: 1), new InstanceEffect.Stop()),
        new("an operator stop ends a back-off and stops the instance", Entry(Want.Wanted, V1, BackingOff(3, T0 + Unit, 1)), new InstanceEvent.OperatorStop(1), Entry(Want.Held, V1, Stopping(), heldAt: 1), new InstanceEffect.Stop()),
        new("an operator stop of an unwanted instance keeps it unwanted", Entry(Want.Unwanted, V1, Running(V1)), new InstanceEvent.OperatorStop(1), Entry(Want.Unwanted, V1, Stopping(), heldAt: 1), new InstanceEffect.Stop()),
        new("an operator stop of an unknown instance does nothing", null, new InstanceEvent.OperatorStop(1), null),
        new("an operator start releases a hold", Entry(Want.Held, V1, Absent()), new InstanceEvent.OperatorStart(), Entry(Want.Wanted, V1, Starting()), Start(V1)),
        new("an operator start resets a back-off", Entry(Want.Wanted, V1, BackingOff(6, T0 + (10 * Unit), 1)), new InstanceEvent.OperatorStart(), Entry(Want.Wanted, V1, Starting()), Start(V1)),
        new("an operator start retries a refusal", Entry(Want.Wanted, V1, Refused(V1)), new InstanceEvent.OperatorStart(), Entry(Want.Wanted, V1, Starting()), Start(V1)),
        new("an operator start of a running instance changes nothing", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.OperatorStart(), Entry(Want.Wanted, V1, Running(V1))),
        new("an operator start during a stop starts after it", Entry(Want.Held, V1, Stopping()), new InstanceEvent.OperatorStart(), Entry(Want.Wanted, V1, Stopping())),
        new("an operator reload reloads a running instance", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.OperatorReload(), Entry(Want.Wanted, V1, Reloading()), Reload(V1)),
        new("a sweep confirms a running instance with an idempotent start", Entry(Want.Wanted, V1, Running(V1)), new InstanceEvent.Sweep(), Entry(Want.Wanted, V1, Confirming(V1)), Start(V1)),
        new("a confirmed instance keeps its incarnation", Entry(Want.Wanted, V1, Confirming(V1, 77)), new InstanceEvent.StartSettled(RunningState(V1, "", 77)), Entry(Want.Wanted, V1, Running(V1, 77))),
        new("a confirmation of the same incarnation refreshes the health and keeps it", Entry(Want.Wanted, V1, Confirming(V1, 77)), new InstanceEvent.StartSettled(RunningState(V1, "fresh", 77)), Entry(Want.Wanted, V1, new InstancePhase.Running(RunningState(V1, "fresh", 77)))),
        new("a confirmation that finds another incarnation takes it", Entry(Want.Wanted, V1, Confirming(V1, 77)), new InstanceEvent.StartSettled(RunningState(V1, "", 78)), Entry(Want.Wanted, V1, Running(V1, 78))),
        new("a reload that lands during a confirmation waits for it", Entry(Want.Wanted, V1, Confirming(V1)), new InstanceEvent.OperatorReload(), Entry(Want.Wanted, V1, Confirming(V1, 1, true))),
        new("a confirmation that settles runs the reload that waited", Entry(Want.Wanted, V1, Confirming(V1, 1, true)), new InstanceEvent.StartSettled(RunningState(V1)), Entry(Want.Wanted, V1, Reloading(V1)), Reload(V1)),
        new("a dismissed instance does not reload after its confirmation", Entry(Want.Unwanted, V1, Confirming(V1, 1, true)), new InstanceEvent.StartSettled(RunningState(V1)), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),
        new("an unreadable secret backs off like any failed start", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.StartSettled(Failed(Secrets)), Entry(Want.Wanted, V1, BackingOff(1, T0, 1, Secrets))),
        new("an unreadable secret is tried again at the sweep that finds it due", Entry(Want.Wanted, V1, BackingOff(1, T0, 1, Secrets)), new InstanceEvent.Sweep(), Entry(Want.Wanted, V1, Starting(1)), Start(V1)),
        new("a confirmation that fails backs off", Entry(Want.Wanted, V1, Confirming(V1)), new InstanceEvent.StartSettled(Failed(Transient)), Entry(Want.Wanted, V1, BackingOff(1, T0, 1))),
        new("a dismissal during a confirmation waits for it", Entry(Want.Wanted, V1, Confirming(V1)), new InstanceEvent.Dismiss(), Entry(Want.Unwanted, V1, Confirming(V1))),
        new("a start that outruns its budget leaves the instance unknown until it is stopped", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.StartSettled(Failed(Overrun)), Entry(Want.Wanted, V1, Unknown(Overrun, BackingOff(1, T0, 1, Overrun)))),
        new("the stop of an instance whose start outran its budget does not start it again at once", Entry(Want.Wanted, V1, Stopping(BackingOff(1, T0, 1, Overrun))), new InstanceEvent.StopSettled(null), Entry(Want.Wanted, V1, BackingOff(1, T0, 1, Overrun))),
        new("a first call that is not confirmed leaves the instance to be stopped at once because its back-off is due", Entry(Want.Wanted, V1, Starting()), new InstanceEvent.StartSettled(Failed(Unconfirmed)), Entry(Want.Wanted, V1, Stopping(BackingOff(1, T0, 1, Unconfirmed))), new InstanceEffect.Stop()),
        new("a later call that is not confirmed leaves the instance unknown until the sweep after its back-off", Entry(Want.Wanted, V1, Starting(1)), new InstanceEvent.StartSettled(Failed(Unconfirmed)), Entry(Want.Wanted, V1, Unknown(Unconfirmed, BackingOff(2, T0 + Unit, 1, Unconfirmed)))),
        new("the stop of an instance whose call was not confirmed starts it again at once when its back-off is due", Entry(Want.Wanted, V1, Stopping(BackingOff(1, T0, 1, Unconfirmed))), new InstanceEvent.StopSettled(null), Entry(Want.Wanted, V1, Starting(1)), Start(V1)),
        new("an unknown instance is stopped at the sweep and then backs off", Entry(Want.Wanted, V1, Unknown(Overrun, BackingOff(1, T0 + Unit, 1, Overrun))), new InstanceEvent.Sweep(), Entry(Want.Wanted, V1, Stopping(BackingOff(1, T0 + Unit, 1, Overrun))), new InstanceEffect.Stop()),
        new("the stop of an unknown instance leads to its back-off", Entry(Want.Wanted, V1, Stopping(BackingOff(1, T0 + Unit, 1, Overrun))), new InstanceEvent.StopSettled(null), Entry(Want.Wanted, V1, BackingOff(1, T0 + Unit, 1, Overrun))),
        new("a dismissed unknown instance is stopped and then forgotten", Entry(Want.Unwanted, V1, Unknown(Overrun, BackingOff(1, T0 + Unit, 1, Overrun))), new InstanceEvent.Sweep(), Entry(Want.Unwanted, V1, Stopping()), new InstanceEffect.Stop()),
        new("a held back-off is stopped once and then left absent", Entry(Want.Held, V1, Stopping()), new InstanceEvent.StopSettled(null), Entry(Want.Held, V1, Absent())),
        new("an operator hold survives a set of the same generation", Entry(Want.Held, V1, Absent(), heldAt: 5), new InstanceEvent.Desire(V1, 5), Entry(Want.Held, V1, Absent(), 5, 5)),
        new("an operator hold survives an older set", Entry(Want.Held, V1, Absent(), 3, 5), new InstanceEvent.Desire(V1, 4), Entry(Want.Held, V1, Absent(), 4, 5)),
        new("a strictly newer set clears an operator hold", Entry(Want.Held, V1, Absent(), 5, 5), new InstanceEvent.Desire(V1, 6), Entry(Want.Wanted, V1, Starting(0, V1, 6), 6, 5), new InstanceEffect.Start(V1, 6)),
        new("a refusal is retried by a set of a newer generation", Entry(Want.Wanted, V1, Refused(V1, 1)), new InstanceEvent.Desire(V1, 2), Entry(Want.Wanted, V1, Starting(0, V1, 2), 2), new InstanceEffect.Start(V1, 2)),
        new("a refusal stands for a set of the same generation", Entry(Want.Wanted, V1, Refused(V1, 1)), new InstanceEvent.Desire(V1, 1), Entry(Want.Wanted, V1, Refused(V1, 1))),
        new("an operator reload during a reload joins it", Entry(Want.Wanted, V1, Reloading()), new InstanceEvent.OperatorReload(), Entry(Want.Wanted, V1, Reloading())),
    ];

    public static IEnumerable<object[]> Transitions() => Rows.Select(row => new object[] { row.Name });

    [Theory]
    [MemberData(nameof(Transitions))]
    public void A_state_and_an_event_give_a_new_state_and_its_effects(string name)
    {
        var row = Rows.Single(candidate => candidate.Name == name);
        var step = InstanceMachine.Transition(row.Before, row.Event, T0);

        step.Entry.Should().Be(row.After);
        step.Effects.Should().Equal(row.Effects);
    }

    [Fact]
    public void A_configuration_change_resets_the_attempts_so_the_next_failure_backs_off_for_nothing()
    {
        var restarted = InstanceMachine.Transition(Entry(Want.Wanted, V1, BackingOff(4, T0 + (7 * Unit), 1)), new InstanceEvent.Desire(V2, 1), T0);
        var failed = InstanceMachine.Transition(restarted.Entry, new InstanceEvent.StartSettled(Failed(Transient)), T0);

        restarted.Entry!.Phase.Should().BeOfType<InstancePhase.Starting>().Which.Attempts.Should().Be(0);
        failed.Entry!.Phase.Should().BeOfType<InstancePhase.BackingOff>().Which.Should().BeEquivalentTo(new { Attempts = 1, RetryAt = T0 });
    }

    [Fact]
    public void A_settle_that_is_no_outcome_of_a_start_fails_the_start()
    {
        var step = InstanceMachine.Transition(Entry(Want.Wanted, V1, Starting()), new InstanceEvent.StartSettled(new InstanceState.Stopped()), T0);

        step.Entry!.Phase.Should().BeOfType<InstancePhase.BackingOff>().Which.Fault.Code.Should().Be(InstanceFaults.StartFailed);
        step.Effects.Should().BeEmpty();
    }

    [Fact]
    public void An_event_never_starts_a_second_step_while_one_is_in_flight()
    {
        var inFlight = Rows.Where(row => row.Before?.Phase is InstancePhase.Starting or InstancePhase.Reloading or InstancePhase.Stopping
            && row.Event is not (InstanceEvent.StartSettled or InstanceEvent.StopSettled)).ToList();

        inFlight.Should().NotBeEmpty();
        foreach (var row in inFlight)
        {
            InstanceMachine.Transition(row.Before, row.Event, T0).Effects.Should().BeEmpty(row.Name);
        }
    }

    private static readonly IReadOnlyList<(InstanceEntry? Entry, InstanceOperation Operation, string? Code)> RefusalRows =
    [
        (null, new InstanceOperation.Stop(), null),
        (null, new InstanceOperation.Start(), OperatorCodes.NotEnabled),
        (Entry(Want.Unwanted, V1, Running(V1)), new InstanceOperation.Start(), OperatorCodes.NotEnabled),
        (Entry(Want.Wanted, V1, Absent()), new InstanceOperation.Start(), null),
        (Entry(Want.Held, V1, Absent()), new InstanceOperation.Start(), null),
        (null, new InstanceOperation.Reload(), OperatorCodes.NotEnabled),
        (Entry(Want.Unwanted, V1, Running(V1)), new InstanceOperation.Reload(), OperatorCodes.NotEnabled),
        (Entry(Want.Wanted, V1, Running(V1)), new InstanceOperation.Reload(), null),
        (Entry(Want.Wanted, V1, Reloading()), new InstanceOperation.Reload(), null),
        (Entry(Want.Wanted, V1, Starting()), new InstanceOperation.Reload(), OperatorCodes.NotRunning),
        (Entry(Want.Wanted, V1, Confirming(V1)), new InstanceOperation.Reload(), null),
        (Entry(Want.Wanted, V1, BackingOff(1, T0, 1)), new InstanceOperation.Reload(), OperatorCodes.NotRunning),
        (Entry(Want.Wanted, V1, Refused(V1)), new InstanceOperation.Reload(), OperatorCodes.NotRunning),
        (Entry(Want.Held, V1, Absent()), new InstanceOperation.Reload(), OperatorCodes.NotRunning),
        (Entry(Want.Wanted, V1, Stopping()), new InstanceOperation.Reload(), OperatorCodes.NotRunning),
    ];

    public static IEnumerable<object[]> Refusals() => Enumerable.Range(0, RefusalRows.Count).Select(index => new object[] { index });

    [Theory]
    [MemberData(nameof(Refusals))]
    public void An_operation_is_refused_in_todays_cases(int index)
    {
        var (entry, operation, code) = RefusalRows[index];
        var refusal = InstanceMachine.Refusal(Guid.Empty, entry, operation);

        refusal?.Code.Should().Be(code);
        (refusal is null).Should().Be(code is null);
    }

    [Fact]
    public void A_reload_refusal_names_the_remedy_of_an_enabled_and_a_disabled_instance()
    {
        var enabled = InstanceMachine.Refusal(Guid.Empty, Entry(Want.Wanted, V1, Absent()), new InstanceOperation.Reload());
        var disabled = InstanceMachine.Refusal(Guid.Empty, null, new InstanceOperation.Reload());

        enabled!.Message.Should().Contain("Check its health for the reason");
        disabled!.Message.Should().Contain("Enable it before attempting reload");
    }

    private static readonly IReadOnlyList<(OperatorGoal Goal, InstanceEntry? Entry, string Expected)> JudgementRows =
    [
        (OperatorGoal.Stopped, Entry(Want.Held, V1, Stopping()), "pending"),
        (OperatorGoal.Stopped, Entry(Want.Held, V1, Absent()), nameof(OperatorAnswer.Accepted)),
        (OperatorGoal.Stopped, null, nameof(OperatorAnswer.Accepted)),
        (OperatorGoal.Stopped, Entry(Want.Held, V1, Unknown(Transient)), InstanceFaults.StartFailed),
        (OperatorGoal.Started, Entry(Want.Wanted, V1, Starting()), "pending"),
        (OperatorGoal.Reloaded, Entry(Want.Wanted, V1, Confirming(V1)), "pending"),
        (OperatorGoal.Started, Entry(Want.Wanted, V1, Confirming(V1)), "pending"),
        (OperatorGoal.Reloaded, Entry(Want.Wanted, V1, Confirming(V1, 1, true)), "pending"),
        (OperatorGoal.Stopped, Entry(Want.Held, V1, Confirming(V1)), "pending"),
        (OperatorGoal.Started, Entry(Want.Wanted, V1, Reloading()), "pending"),
        (OperatorGoal.Started, Entry(Want.Wanted, V1, Running(V1)), nameof(OperatorAnswer.Accepted)),
        (OperatorGoal.Started, Entry(Want.Wanted, V1, BackingOff(1, T0, 1)), InstanceFaults.StartFailed),
        (OperatorGoal.Started, Entry(Want.Wanted, V1, Refused(V1)), InstanceFaults.NotStartable),
        (OperatorGoal.Started, Entry(Want.Held, V1, Absent()), OperatorCodes.NotRunning),
        (OperatorGoal.Started, null, OperatorCodes.NotRunning),
    ];

    public static IEnumerable<object[]> Judgements() => Enumerable.Range(0, JudgementRows.Count).Select(index => new object[] { index });

    [Theory]
    [MemberData(nameof(Judgements))]
    public void A_waiting_operation_is_answered_when_the_instance_settles(int index)
    {
        var (goal, entry, expected) = JudgementRows[index];
        var answer = InstanceMachine.Judge(Guid.Empty, goal, entry);

        var shown = answer switch
        {
            Verdict.Pending => "pending",
            Verdict.Answered { Answer: OperatorAnswer.Accepted } => nameof(OperatorAnswer.Accepted),
            Verdict.Answered { Answer: OperatorAnswer.Refused refused } => refused.Code,
            _ => throw new InvalidOperationException(),
        };
        shown.Should().Be(expected);
    }

    private static readonly IReadOnlyList<(InstanceEntry Entry, Type Expected)> ObservationRows =
    [
        (Entry(Want.Wanted, V1, Absent()), typeof(InstanceState.Stopped)),
        (Entry(Want.Wanted, V1, Starting()), typeof(InstanceState.Starting)),
        (Entry(Want.Wanted, V1, Reloading()), typeof(InstanceState.Starting)),
        (Entry(Want.Wanted, V1, Running(V1)), typeof(InstanceState.Running)),
        (Entry(Want.Wanted, V1, BackingOff(1, T0, 1)), typeof(InstanceState.Failed)),
        (Entry(Want.Wanted, V1, Refused(V1)), typeof(InstanceState.Failed)),
        (Entry(Want.Unwanted, V1, Stopping()), typeof(InstanceState.Stopping)),
        (Entry(Want.Unwanted, V1, Unknown(Transient)), typeof(InstanceState.Failed)),
    ];

    public static IEnumerable<object[]> Observations() => Enumerable.Range(0, ObservationRows.Count).Select(index => new object[] { index });

    [Theory]
    [MemberData(nameof(Observations))]
    public void Every_phase_is_observed_as_one_instance_state(int index) =>
        InstanceMachine.Observe(ObservationRows[index].Entry).Should().BeOfType(ObservationRows[index].Expected);

    private static readonly IReadOnlyList<(InstanceEntry Entry, StartFailures? Expected)> FailureRows =
    [
        (Entry(Want.Wanted, V1, Absent()), null),
        (Entry(Want.Wanted, V1, Starting()), null),
        (Entry(Want.Wanted, V1, Starting(2)), new StartFailures(2, null)),
        (Entry(Want.Wanted, V1, Reloading()), null),
        (Entry(Want.Wanted, V1, Running(V1)), null),
        (Entry(Want.Wanted, V1, Confirming(V1)), null),
        (Entry(Want.Wanted, V1, BackingOff(3, T0 + Unit, 1)), new StartFailures(3, T0 + Unit)),
        (Entry(Want.Wanted, V1, Refused(V1)), null),
        (Entry(Want.Wanted, V1, Unknown(Unconfirmed, BackingOff(2, T0, 1))), new StartFailures(2, T0)),
        (Entry(Want.Wanted, V1, Unknown(Transient)), null),
        (Entry(Want.Wanted, V1, Stopping(BackingOff(4, T0, 1))), new StartFailures(4, T0)),
        (Entry(Want.Unwanted, V1, Stopping()), null),
    ];

    public static IEnumerable<object[]> FailureCases() => Enumerable.Range(0, FailureRows.Count).Select(index => new object[] { index });

    [Theory]
    [MemberData(nameof(FailureCases))]
    public void Every_phase_tells_the_failed_starts_and_the_next_try_it_holds(int index) =>
        InstanceMachine.FailuresOf(FailureRows[index].Entry).Should().Be(FailureRows[index].Expected);

    private static InstanceEntry Entry(Want want, InstanceBuild build, InstancePhase phase, long generation = 1, long heldAt = 0) => new(want, build, phase, generation, heldAt);

    private static InstanceEffect Start(InstanceBuild build, long generation = 1) => new InstanceEffect.Start(build, generation);

    private static InstanceEffect Reload(InstanceBuild build, long generation = 1) => new InstanceEffect.Reload(build, generation);

    private static InstancePhase Stopping(InstancePhase? after = null) => new InstancePhase.Stopping(after ?? new InstancePhase.Absent());

    private static InstancePhase Unknown(Fault fault, InstancePhase? after = null) => new InstancePhase.Unknown(fault, after ?? new InstancePhase.Absent());

    private static InstancePhase Refused(InstanceBuild build, long at = 1) => new InstancePhase.Refused(Refusal, build, at);

    private static InstancePhase Confirming(InstanceBuild build, long incarnation = 1, bool reloadAfter = false) => new InstancePhase.Confirming(new InstancePhase.Running(RunningState(build, "", incarnation)), reloadAfter);

    private static InstancePhase Absent() => new InstancePhase.Absent();

    private static InstancePhase Starting(int attempts = 0, InstanceBuild? on = null, long at = 1) => new InstancePhase.Starting(attempts, on ?? V1, at);

    private static InstancePhase Reloading(InstanceBuild? on = null) => new InstancePhase.Reloading(on ?? V1, 1);

    private static InstancePhase MovedStarting() => new InstancePhase.Starting(0, V1, 1, Moved: true);

    private static InstancePhase Running(InstanceBuild build, long incarnation = 1) => new InstancePhase.Running(RunningState(build, "", incarnation));

    private static InstancePhase BackingOff(int attempts, DateTimeOffset retryAt, long failedOn, Fault? fault = null) =>
        new InstancePhase.BackingOff(attempts, retryAt, failedOn, fault ?? Transient);

    private static InstanceState.Running RunningState(InstanceBuild build, string message = "", long incarnation = 1) =>
        new(Contracts, build, ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, message.Length == 0 ? null : message, T0), incarnation);

    private static InstanceState.Failed Failed(Fault fault) => new(fault);

}
