using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Supervision;
using Xunit;

namespace Reeve.PluginHost.Tests.Supervision;

public sealed class SupervisorCoreTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly OrderLog order = new();
    private readonly ScriptedControl control;
    private readonly RecordingStore store;

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private static DesiredInstances Set(params (Guid Id, long Version)[] instances) =>
        new([.. instances.Select(instance => new DesiredInstance(instance.Id, Build(instance.Version)))]);

    private static Task<OperatorAnswer> Operate(SupervisorCore core, Guid id, InstanceOperation operation) =>
        core.OperateAsync(id, operation);

    private static async Task Settled(SupervisorCore core, params Guid[] ids)
    {
        foreach (var id in ids)
        {
            await Operate(core, id, new InstanceOperation.Start());
            await Operate(core, id, new InstanceOperation.Start());
        }
    }

    private static async Task NoMoveUnderWay(SupervisorCore core)
    {
        using var guard = new CancellationTokenSource(Guard);
        while (core.MovesUnderWay)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), guard.Token);
        }
    }

    private Task Forgotten(Guid id) =>
        store.WhenWritten(state => state.Instances.All(instance => instance.InstanceId != id));

    public SupervisorCoreTests()
    {
        control = new ScriptedControl(order);
        store = new RecordingStore(order);
    }

    private SupervisorCore Core(ILogger? logger = null) => new(control, store, clock, "build-1", logger ?? NullLogger.Instance);

    private static InstanceState.Running Running(long version, long incarnation = 7) =>
        new(["input"], Build(version), new byte[] { 1, 2 }, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), incarnation);

    [Fact]
    public async Task A_moved_instance_is_started_again_and_one_whose_migrate_call_failed_stays_running_and_is_not_counted()
    {
        var moving = Guid.NewGuid();
        var failing = Guid.NewGuid();
        var core = await RunningAsync(moving, failing);
        control.Answer(moving, () => Running(1, incarnation: 8));

        var moved = await core.MoveAsync(
            [new Migration(moving, 7, () => Task.CompletedTask), new Migration(failing, 7, () => throw new TimeoutException())],
            CancellationToken.None).WaitAsync(Guard);

        moved.Should().Be(new SpreadAnswer.Moving(1));
        await Settled(core, moving);
        IncarnationOf(core, moving).Should().Be(8);
        IncarnationOf(core, failing).Should().Be(7);
        control.Log.Count(line => line.Contains(failing.ToString(), StringComparison.Ordinal)).Should().Be(1);
        core.MovesUnderWay.Should().BeFalse();
    }

    [Fact]
    public async Task A_spread_with_no_answer_within_the_budget_is_unanswered_and_a_late_move_is_still_followed()
    {
        var id = Guid.NewGuid();
        var core = await RunningAsync(id);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Answer(id, () => Running(1, incarnation: 8));
        using var bound = new CancellationTokenSource(SupervisorTimings.SpreadBudget, clock);

        var moving = core.MoveAsync([new Migration(id, 7, () => answer.Task)], bound.Token);
        clock.Advance(SupervisorTimings.SpreadBudget);
        var moved = await moving.WaitAsync(Guard);

        moved.Should().Be(new SpreadAnswer.Unanswered());
        core.MovesUnderWay.Should().BeTrue();
        IncarnationOf(core, id).Should().Be(7);

        control.Hold(id, "start");
        var calls = control.Calls(control.Log.Count + 1);
        answer.SetResult();
        await calls;
        core.MovesUnderWay.Should().BeTrue();
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        control.Let(id, "start");
        await Settled(core, id);

        IncarnationOf(core, id).Should().Be(8);
        await NoMoveUnderWay(core);
    }

    [Fact]
    public async Task A_move_during_the_confirmation_of_an_instance_starts_it_again_when_the_confirmation_found_the_old_copy()
    {
        var id = Guid.NewGuid();
        var core = await RunningAsync(id);
        control.Hold(id, "start");
        var confirming = control.Calls(control.Log.Count + 1);
        await core.SweepAsync();
        await confirming;

        var moved = await core.MoveAsync([new Migration(id, 7, () => Task.CompletedTask)], CancellationToken.None).WaitAsync(Guard);

        moved.Should().Be(new SpreadAnswer.Moving(1));
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        var again = control.Calls(control.Log.Count + 1);
        control.Let(id, "start");
        await again;
        await Settled(core, id);
        core.MovesUnderWay.Should().BeFalse();
    }

    private async Task<SupervisorCore> RunningAsync(params Guid[] ids)
    {
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        foreach (var id in ids)
        {
            control.Answer(id, () => Running(1));
        }

        await core.EnsureAsync(Set([.. ids.Select(id => (id, 1L))]));
        await Settled(core, ids);
        return core;
    }

    private static long IncarnationOf(SupervisorCore core, Guid id) =>
        core.Observed().Instances.Single(instance => instance.InstanceId == id).Incarnation;

    [Fact]
    public async Task A_sweep_sends_a_start_to_every_instance_the_supervisor_holds_as_running()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(first, () => Running(1));
        control.Answer(second, () => Running(1));
        await core.EnsureAsync(Set((first, 1), (second, 1)));
        await Settled(core, first, second);

        await core.SweepAsync();
        await control.Calls(4);

        control.Log.Should().BeEquivalentTo([$"start:{first}", $"start:{second}", $"start:{first}", $"start:{second}"]);
    }

    [Fact]
    public async Task A_sweep_confirm_that_is_not_confirmed_stops_the_instance_and_starts_it_again_without_another_sweep()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Operate(core, id, new InstanceOperation.Start());
        var calls = 0;
        control.Answer(id, () => ++calls == 1 ? throw new InvalidOperationException("The silo does not answer.") : Running(1));

        await core.SweepAsync();
        await control.Calls(4);
        await Operate(core, id, new InstanceOperation.Start());

        control.Log.Should().Equal($"start:{id}", $"start:{id}", $"stop:{id}", $"start:{id}");
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task A_confirm_that_is_in_flight_during_a_sweep_and_then_fails_is_stopped_and_started_again_without_another_sweep()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Operate(core, id, new InstanceOperation.Start());
        var calls = 0;
        control.Answer(id, () => ++calls == 1 ? throw new InvalidOperationException("The silo died.") : Running(1));
        control.Hold(id, "start");
        await core.SweepAsync();
        await control.Calls(2);
        await core.SweepAsync();

        control.Let(id, "start");
        await control.Calls(4);
        await Operate(core, id, new InstanceOperation.Start());

        control.Log.Should().Equal($"start:{id}", $"start:{id}", $"stop:{id}", $"start:{id}");
    }

    [Fact]
    public async Task A_stop_that_is_in_flight_during_a_sweep_and_then_fails_is_asked_again_once_without_another_sweep()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Operate(core, id, new InstanceOperation.Start());
        var calls = 0;
        control.Answer(id, () => ++calls == 1 ? throw new InvalidOperationException("The silo died.") : Running(1));
        control.FailOnce(id, "stop");
        control.Hold(id, "stop");
        await core.SweepAsync();
        await control.Calls(3);
        await core.SweepAsync();

        control.Let(id, "stop");
        await control.Calls(5);
        await Operate(core, id, new InstanceOperation.Start());

        control.Log.Should().Equal($"start:{id}", $"start:{id}", $"stop:{id}", $"stop:{id}", $"start:{id}");
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task A_start_that_keeps_failing_unconfirmed_is_tried_again_once_at_once_and_then_waits_for_its_back_off_to_be_due()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(id, () => throw new InvalidOperationException("The silo does not answer."));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Unknown && instance.Attempts == 2));
        control.Log.Should().Equal($"start:{id}", $"stop:{id}", $"start:{id}");

        clock.Advance(SupervisorTimings.EnsureInterval);
        await core.SweepAsync();
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Unknown && instance.Attempts == 3));

        control.Log.Should().Equal($"start:{id}", $"stop:{id}", $"start:{id}", $"stop:{id}", $"start:{id}");
    }

    [Fact]
    public async Task Every_change_of_state_stamps_a_later_observation_and_an_unchanged_state_keeps_its_stamp()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Hold(id, "start");
        var before = core.Observed().Stamp;

        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(1);
        var changed = core.Observed().Stamp;

        before.Precedes(changed).Should().BeTrue();
        changed.Precedes(before).Should().BeFalse();
        core.Observed().Stamp.Should().Be(changed);
    }

    [Fact]
    public async Task A_reactivation_stores_a_later_epoch_before_it_answers_so_every_observation_of_the_earlier_activation_precedes_its_own()
    {
        var id = Guid.NewGuid();
        var first = Core();
        await first.ResumeAsync(new SupervisorState());
        control.Answer(id, () => Running(1));
        await first.EnsureAsync(Set((id, 1)));
        await control.Calls(1);
        await first.EnsureAsync(Set((id, 1)));
        var late = first.Observed().Stamp;
        first.Close();
        var stored = store.Writes[^1];

        var second = Core();
        await second.ResumeAsync(stored);
        var resumed = second.Observed().Stamp;

        resumed.Epoch.Should().Be(stored.Epoch + 1);
        store.Writes.Should().Contain(state => state.Epoch == resumed.Epoch && state.Lineage == resumed.Lineage);
        resumed.Sequence.Should().BeLessThan(late.Sequence);
        late.Precedes(resumed).Should().BeTrue();
        resumed.Precedes(late).Should().BeFalse();
    }

    [Fact]
    public async Task A_supervisor_whose_stored_state_was_emptied_starts_a_new_lineage_that_no_earlier_observation_orders_against()
    {
        var first = Core();
        await first.ResumeAsync(new SupervisorState());
        var earlier = first.Observed().Stamp;

        var emptied = Core();
        await emptied.ResumeAsync(new SupervisorState());
        var fresh = emptied.Observed().Stamp;

        fresh.Lineage.Should().NotBe(earlier.Lineage);
        earlier.Precedes(fresh).Should().BeFalse();
        fresh.Precedes(earlier).Should().BeFalse();
    }

    [Fact]
    public async Task A_reload_of_a_running_instance_sent_to_a_deactivated_supervisor_answers_an_unknown_outcome_and_runs_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        (await Operate(core, id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        core.Close();

        var answer = await Operate(core, id, new InstanceOperation.Reload()).WaitAsync(Guard);

        answer.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.Unconfirmed);
        control.Log.Should().Equal($"start:{id}");
    }

    [Fact]
    public async Task An_operation_whose_commit_meets_a_deactivation_answers_an_unknown_outcome_and_runs_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        (await Operate(core, id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        store.Hold();

        var reload = Operate(core, id, new InstanceOperation.Reload());
        await store.Entered;
        core.Close();
        store.Let();
        var answer = await reload.WaitAsync(Guard);

        answer.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.Unconfirmed);
        control.Log.Should().Equal($"start:{id}");
    }

    [Fact]
    public async Task A_set_that_dismisses_an_instance_during_its_start_stops_it_once_the_start_ends()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Hold(id, "start");
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(1);

        await core.EnsureAsync(Set());
        control.Let(id, "start");
        await control.Calls(2);

        control.Log.Should().Equal($"start:{id}", $"stop:{id}");
        await Forgotten(id);
        core.Observed().Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task The_same_set_retries_a_due_start()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData)));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.BackingOff));
        control.Answer(id, () => Running(1));

        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(2);

        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task An_unready_instance_keeps_running_while_its_neighbour_is_stopped_and_another_is_started()
    {
        var unready = Guid.NewGuid();
        var dropped = Guid.NewGuid();
        var added = Guid.NewGuid();
        var core = Core();
        control.Answer(unready, () => Running(1));
        control.Answer(dropped, () => Running(1));
        control.Answer(added, () => Running(1));
        await core.EnsureAsync(Set((unready, 1), (dropped, 1)));
        await Settled(core, unready, dropped);
        var incarnation = core.Observed().Instances.Single(instance => instance.InstanceId == unready).Incarnation;

        var ensured = await core.EnsureAsync(Set((added, 1)) with { Unready = [unready] });
        await control.Calls(5);
        await Settled(core, unready, added);
        await Forgotten(dropped);

        ensured.Instances.Single(instance => instance.InstanceId == unready).State.Should().BeOfType<InstanceState.Running>();
        var observed = core.Observed().Instances;
        observed.Select(instance => instance.InstanceId).Should().BeEquivalentTo([unready, added]);
        observed.Should().OnlyContain(instance => instance.State is InstanceState.Running);
        observed.Single(instance => instance.InstanceId == unready).Incarnation.Should().Be(incarnation);
        control.Log.Should().Contain([$"stop:{dropped}", $"start:{added}"]).And.NotContain([$"stop:{unready}", $"reload:{unready}"]);
    }

    [Fact]
    public async Task An_unready_instance_the_supervisor_does_not_know_is_not_started()
    {
        var core = Core();

        var observed = await core.EnsureAsync(Set() with { Unready = [Guid.NewGuid()] });

        observed.Instances.Should().BeEmpty();
        control.Log.Should().BeEmpty();
    }

    [Fact]
    public async Task The_same_set_twice_restarts_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Settled(core, id);

        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(2);
        await Settled(core, id);

        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task A_refused_start_is_tried_again_after_five_minutes_and_not_before()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.NotStartable, "It is not startable.", NoData)));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Refused));
        control.Answer(id, () => Running(1));

        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        var early = await core.EnsureAsync(Set((id, 1)));
        clock.Advance(TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(2);
        await Settled(core, id);

        early.Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task An_instance_a_set_dropped_is_started_again_by_the_next_set_that_lists_it()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Settled(core, id);

        await core.EnsureAsync(Set());
        await Forgotten(id);
        core.Observed().Instances.Should().BeEmpty();
        await core.EnsureAsync(Set((id, 1)));
        await Settled(core, id);

        control.Log.Should().Equal($"start:{id}", $"stop:{id}", $"start:{id}");
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task A_supervisor_that_resumes_during_a_start_warns_once_with_the_names_of_all_instances_that_were_starting_and_starts_them_again()
    {
        var running = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var interrupted = Core();
        control.Answer(running, () => Running(1));
        control.Answer(first, () => Running(1));
        control.Answer(second, () => Running(1));
        await interrupted.EnsureAsync(Set((running, 1)));
        await Settled(interrupted, running);
        control.Hold(first, "start");
        control.Hold(second, "start");
        await interrupted.EnsureAsync(Set((running, 1), (first, 1), (second, 1)));
        await control.Calls(4);
        interrupted.Close();
        var logs = new RecordingLoggerFactory();
        control.Let(first, "start");
        control.Let(second, "start");

        var core = Core(logs.CreateLogger("supervisor"));
        await core.ResumeAsync(store.Writes[^1]);
        await Settled(core, running, first, second);

        logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message
            .Should().Contain(first.ToString()).And.Contain(second.ToString()).And.Contain("fixture.plugin").And.NotContain(running.ToString());
        core.Observed().Instances.Should().OnlyContain(instance => instance.State is InstanceState.Running);
    }

    [Fact]
    public async Task A_supervisor_that_resumes_with_every_start_finished_warns_about_nothing()
    {
        var id = Guid.NewGuid();
        var earlier = Core();
        control.Answer(id, () => Running(1));
        await earlier.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Starting));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Idle));
        earlier.Close();
        var logs = new RecordingLoggerFactory();

        await Core(logs.CreateLogger("supervisor")).ResumeAsync(store.Writes[^1]);

        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_back_off_waits_for_its_interval_on_the_clock()
    {
        var id = Guid.NewGuid();
        var core = Core();
        var failure = new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData));
        control.Answer(id, failure);
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Attempts == 1));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Attempts == 2));

        await core.EnsureAsync(Set((id, 1)));
        clock.Advance(SupervisorTimings.EnsureInterval - TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set((id, 1)));
        control.Log.Should().HaveCount(2);

        control.Answer(id, () => Running(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(3);

        control.Log.Should().HaveCount(3);
    }

    [Fact]
    public async Task The_observation_counts_failed_starts_with_the_next_try_until_a_start_succeeds()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData)));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Attempts == 1));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Attempts == 2));

        var failed = core.Observed().Instances.Single().Failures;
        control.Answer(id, () => Running(1));
        clock.Advance(SupervisorTimings.EnsureInterval);
        await core.EnsureAsync(Set((id, 1)));
        await Settled(core, id);

        failed.Should().Be(new StartFailures(2, clock.GetUtcNow()));
        core.Observed().Instances.Single().Failures.Should().BeNull();
    }

    [Fact]
    public async Task An_instance_that_ended_by_itself_is_observed_with_its_fault_and_started_by_the_next_set()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Settled(core, id);
        var fault = new Fault(InstanceFaults.ProcessEnded, "It crashed.", NoData);

        await core.EndedAsync(id, 7, fault);

        var observed = core.Observed().Instances.Single();
        observed.State.Should().BeOfType<InstanceState.Failed>().Which.Fault.Should().Be(fault);
        observed.Failures.Should().Be(new StartFailures(1, clock.GetUtcNow()));
        control.Log.Should().HaveCount(1);
        await core.EnsureAsync(Set((id, 1)));
        await control.Calls(2);
    }

    [Fact]
    public async Task A_resumed_supervisor_starts_its_wanted_instances_and_keeps_a_stored_back_off()
    {
        var wanted = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        var retryAt = clock.GetUtcNow() + SupervisorTimings.EnsureInterval;
        var persisted = new SupervisorState
        {
            Instances =
            [
                new PersistedInstance(wanted, PersistedWant.Wanted, Build(1), PersistedPhase.Idle, 0, null, null),
                new PersistedInstance(waiting, PersistedWant.Wanted, Build(1), PersistedPhase.BackingOff, 2, retryAt, InstanceFaults.StartFailed),
            ],
        };
        control.Answer(wanted, () => Running(1));
        var core = Core();

        await core.ResumeAsync(persisted);
        await control.Calls(1);
        var observed = core.Observed();

        control.Log.Should().Equal($"start:{wanted}");
        observed.Instances.Single(instance => instance.InstanceId == waiting).State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_start_that_ends_its_supervisor_every_time_is_tried_again_once_at_once_and_then_after_a_growing_delay()
    {
        var id = Guid.NewGuid();
        control.Answer(id, () => Running(1));
        control.Hold(id, "start");
        await Core().EnsureAsync(Set((id, 1)));
        await control.Calls(1);

        await Core().ResumeAsync(store.Writes[^1]);
        await control.Calls(2);
        control.Log.Should().Equal($"start:{id}", $"start:{id}");

        var third = Core();
        await third.ResumeAsync(store.Writes[^1]);
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.BackingOff && instance.Attempts == 2));
        clock.Advance(SupervisorTimings.EnsureInterval - TimeSpan.FromSeconds(1));
        var waiting = await third.EnsureAsync(Set((id, 1)));
        waiting.Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
        control.Log.Should().Equal($"start:{id}", $"start:{id}", $"stop:{id}");

        clock.Advance(TimeSpan.FromSeconds(1));
        await third.EnsureAsync(Set((id, 1)));
        await control.Calls(4);
        await Core().ResumeAsync(store.Writes[^1]);
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.BackingOff && instance.Attempts == 3));

        store.Writes[^1].Instances.Single().RetryAt.Should().Be(clock.GetUtcNow() + StartBackoff.DelayAfter(3, SupervisorTimings.EnsureInterval));
    }

    [Fact]
    public async Task A_start_that_succeeded_is_not_counted_when_the_supervisor_ends_later()
    {
        var id = Guid.NewGuid();
        control.Answer(id, () => Running(1));
        await Core().EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Idle));
        control.Hold(id, "start");

        await Core().ResumeAsync(store.Writes[^1]);
        await control.Calls(2);

        store.Writes[^1].Instances.Single().Should().Match<PersistedInstance>(instance => instance.Phase == PersistedPhase.Starting && instance.Attempts == 0);
    }

    [Fact]
    public async Task A_newer_configuration_ends_the_back_off_of_a_start_that_ended_its_supervisor()
    {
        var id = Guid.NewGuid();
        control.Answer(id, () => Running(2));
        var core = Core();
        await core.ResumeAsync(new SupervisorState
        {
            Instances = [new PersistedInstance(id, PersistedWant.Wanted, Build(1), PersistedPhase.Starting, 4, null, null)],
        });
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.BackingOff));

        await core.EnsureAsync(Set((id, 2)));
        await control.Calls(2);

        control.Log.Should().Equal($"stop:{id}", $"start:{id}");
    }

    [Fact]
    public async Task An_operator_reload_answers_when_the_reload_ends_and_a_reload_of_a_stopped_instance_is_refused()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        (await Operate(core, id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        control.Hold(id, "reload");

        var reload = Operate(core, id, new InstanceOperation.Reload());
        await control.Calls(2);
        reload.IsCompleted.Should().BeFalse();
        control.Let(id, "reload");
        var answer = await reload.WaitAsync(Guard);

        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        await core.EnsureAsync(Set());
        (await Operate(core, id, new InstanceOperation.Reload())).Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotEnabled);
        (await Operate(core, Guid.NewGuid(), new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotEnabled);
    }

    [Fact]
    public async Task The_state_with_the_mark_of_a_starting_instance_is_stored_before_its_start_runs()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        control.Hold(id, "start");
        store.Hold();

        var ensure = core.EnsureAsync(Set((id, 1)));
        await store.Entered;
        store.Let();
        await ensure;
        await control.Calls(1);

        order.Entries().Should().Equal("write", $"start:{id}");
        store.Writes.Single().Instances.Single().Phase.Should().Be(PersistedPhase.Starting);
        control.Let(id, "start");
    }

    [Fact]
    public async Task A_failed_write_adopts_nothing_and_launches_nothing_and_the_next_ensure_tries_again()
    {
        var kept = Guid.NewGuid();
        var refused = Guid.NewGuid();
        var core = Core();
        control.Answer(kept, () => Running(1));
        control.Answer(refused, () => Running(1));
        await core.EnsureAsync(Set((kept, 1)));
        await Settled(core, kept);
        store.FailNext = true;

        var failed = () => core.EnsureAsync(Set((refused, 1)));
        await failed.Should().ThrowAsync<IOException>();
        var held = core.Observed();
        await core.EnsureAsync(Set((refused, 1)));
        await control.Calls(3);

        held.Instances.Select(instance => instance.InstanceId).Should().Equal(kept);
        control.Log.Should().BeEquivalentTo([$"start:{kept}", $"stop:{kept}", $"start:{refused}"]);
    }

    [Fact]
    public async Task An_operator_reload_that_cannot_be_stored_reloads_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Settled(core, id);
        store.FailNext = true;

        var failed = () => Operate(core, id, new InstanceOperation.Reload());
        await failed.Should().ThrowAsync<IOException>();

        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        control.Log.Should().Equal($"start:{id}");
    }

    [Fact]
    public async Task A_hung_start_leaves_the_instance_unknown_and_a_dismissal_stops_it_before_it_is_forgotten()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Overrun(id, "start");
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Unknown));

        var dismissed = await core.EnsureAsync(Set());
        await control.Calls(2);
        await Forgotten(id);

        dismissed.Instances.Should().ContainSingle();
        control.Log.Should().Equal($"start:{id}", $"stop:{id}");
        core.Observed().Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sweep_confirms_that_a_running_instance_still_runs()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set((id, 1)));
        await Operate(core, id, new InstanceOperation.Start());
        var incarnation = core.Observed().Instances.Single().Incarnation;

        var swept = await core.EnsureAsync(Set((id, 1)));
        await control.Calls(2);
        await Operate(core, id, new InstanceOperation.Start());

        swept.Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        core.Observed().Instances.Single().Incarnation.Should().Be(incarnation);
        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task An_unreadable_secret_backs_off_and_is_tried_again_at_the_sweep()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.SecretsUnreadable, "The key ring cannot read them.", NoData)));
        await core.EnsureAsync(Set((id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.BackingOff));
        control.Answer(id, () => Running(1));

        var swept = await core.EnsureAsync(Set((id, 1)));
        await control.Calls(2);
        await Operate(core, id, new InstanceOperation.Start());

        swept.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task A_resumed_instance_that_was_stopping_after_a_failed_start_is_stopped_and_then_waits_out_its_back_off()
    {
        var id = Guid.NewGuid();
        var retryAt = clock.GetUtcNow() + SupervisorTimings.EnsureInterval;
        var persisted = new SupervisorState
        {
            Instances = [new PersistedInstance(id, PersistedWant.Wanted, Build(1), PersistedPhase.Unknown, 2, retryAt, null)],
        };
        control.Answer(id, () => Running(1));
        var core = Core();

        await core.ResumeAsync(persisted);
        await control.Calls(1);
        var early = await core.EnsureAsync(Set((id, 1)));

        control.Log.Should().Equal($"stop:{id}");
        early.Instances.Single().State.Should().NotBeOfType<InstanceState.Starting>();
    }

    private sealed class OrderLog
    {
        private readonly object gate = new();
        private readonly List<string> entries = [];

        public void Add(string entry)
        {
            lock (gate)
            {
                entries.Add(entry);
            }
        }

        public IReadOnlyList<string> Entries()
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    private sealed class RecordingStore(OrderLog order) : ISupervisorStore
    {
        private TaskCompletionSource? held;
        private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task.WaitAsync(Guard);

        public void Hold()
        {
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Let() => held?.TrySetResult();

        private readonly object gate = new();
        private readonly List<SupervisorState> writes = [];
        private readonly List<(Func<SupervisorState, bool> Condition, TaskCompletionSource Signal)> waiting = [];

        public bool FailNext { get; set; }

        public IReadOnlyList<SupervisorState> Writes
        {
            get
            {
                lock (gate)
                {
                    return [.. writes];
                }
            }
        }

        public Task WhenWritten(Func<SupervisorState, bool> condition)
        {
            lock (gate)
            {
                if (writes.Any(condition))
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((condition, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        public async Task WriteAsync(SupervisorState state)
        {
            entered.TrySetResult();
            if (held is { } gated)
            {
                await gated.Task.WaitAsync(Guard);
            }

            lock (gate)
            {
                order.Add("write");
                if (FailNext)
                {
                    FailNext = false;
                    throw new IOException("The store is down.");
                }

                writes.Add(state);
                foreach (var (condition, signal) in waiting.ToList())
                {
                    if (condition(state))
                    {
                        waiting.Remove((condition, signal));
                        signal.TrySetResult();
                    }
                }
            }
        }
    }

    private sealed class ScriptedControl(OrderLog order) : IInstanceControl
    {
        private readonly object gate = new();
        private readonly List<string> log = [];
        private readonly Dictionary<Guid, Func<InstanceState>> answers = [];
        private readonly Dictionary<(Guid, string), TaskCompletionSource> holds = [];
        private readonly HashSet<(Guid, string)> overruns = [];
        private readonly HashSet<(Guid, string)> failures = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

        public IReadOnlyList<string> Log
        {
            get
            {
                lock (gate)
                {
                    return [.. log];
                }
            }
        }

        public void Answer(Guid id, InstanceState state) => Answer(id, () => state);

        public void Answer(Guid id, Func<InstanceState> state)
        {
            lock (gate)
            {
                answers[id] = state;
            }
        }

        public void Overrun(Guid id, string step)
        {
            lock (gate)
            {
                overruns.Add((id, step));
            }
        }

        public void FailOnce(Guid id, string step)
        {
            lock (gate)
            {
                failures.Add((id, step));
            }
        }

        public void Hold(Guid id, string step)
        {
            lock (gate)
            {
                holds[(id, step)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Let(Guid id, string step)
        {
            lock (gate)
            {
                holds.Remove((id, step), out var held);
                held?.TrySetResult();
            }
        }

        public Task Calls(int count)
        {
            lock (gate)
            {
                if (log.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        public Task<InstanceState> StartAsync(Guid instanceId, InstanceBuild build) => StepAsync(instanceId, "start");

        public Task<InstanceState> ReloadAsync(Guid instanceId, InstanceBuild build) => StepAsync(instanceId, "reload");

        public Task<InstanceState> StopAsync(Guid instanceId) => StepAsync(instanceId, "stop");

        private async Task<InstanceState> StepAsync(Guid instanceId, string step)
        {
            TaskCompletionSource? hold;
            lock (gate)
            {
                log.Add($"{step}:{instanceId}");
                order.Add($"{step}:{instanceId}");
                foreach (var (count, signal) in waiting.ToList())
                {
                    if (log.Count >= count)
                    {
                        waiting.Remove((count, signal));
                        signal.TrySetResult();
                    }
                }

                hold = holds.GetValueOrDefault((instanceId, step));
            }

            if (hold is not null)
            {
                await hold.Task.WaitAsync(Guard);
            }

            lock (gate)
            {
                if (failures.Remove((instanceId, step)))
                {
                    throw new InvalidOperationException("The silo died.");
                }

                return overruns.Contains((instanceId, step))
                    ? throw new TimeoutException("The call overran.")
                    : step == "stop" ? new InstanceState.Stopped() : answers[instanceId]();
            }
        }
    }
}
