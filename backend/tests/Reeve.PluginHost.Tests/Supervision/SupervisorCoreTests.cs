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
    private readonly ScriptedControl control = new();
    private static readonly OrderLog Order = new();

    private readonly RecordingStore store = new();

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private static DesiredInstances Set(long generation, params (Guid Id, long Version)[] instances) =>
        new(generation, [.. instances.Select(instance => new DesiredInstance(instance.Id, Build(instance.Version)))]);

    private static Task<OperatorAnswer> Operate(SupervisorCore core, Guid id, InstanceOperation operation) =>
        core.OperateAsync(id, operation, core.Observed().Generation);

    private static async Task Settled(SupervisorCore core, params Guid[] ids)
    {
        foreach (var id in ids)
        {
            await Operate(core, id, new InstanceOperation.Start());
            await Operate(core, id, new InstanceOperation.Start());
        }
    }

    public SupervisorCoreTests() => Order.Clear();

    private SupervisorCore Core(ILogger? logger = null) => new(control, store, clock, "build-1", logger ?? NullLogger.Instance);

    private static InstanceState.Running Running(long version) =>
        new(["input"], Build(version), new byte[] { 1, 2 }, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 7);

    [Fact]
    public async Task A_sweep_sends_a_start_to_every_instance_the_supervisor_holds_as_running()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(first, () => Running(1));
        control.Answer(second, () => Running(1));
        await core.EnsureAsync(Set(1, (first, 1), (second, 1)));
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
        await core.EnsureAsync(Set(1, (id, 1)));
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
        await core.EnsureAsync(Set(1, (id, 1)));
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
    public async Task A_start_that_keeps_failing_unconfirmed_is_tried_again_once_at_once_and_then_waits_for_its_back_off_to_be_due()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Answer(id, () => throw new InvalidOperationException("The silo does not answer."));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Unknown && instance.Attempts == 2));
        control.Log.Should().Equal($"start:{id}", $"stop:{id}", $"start:{id}");

        clock.Advance(SupervisorTimings.EnsureInterval);
        await core.SweepAsync();
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Unknown && instance.Attempts == 3));

        control.Log.Should().Equal($"start:{id}", $"stop:{id}", $"start:{id}", $"stop:{id}", $"start:{id}");
    }

    [Fact]
    public async Task An_older_set_sent_after_a_newer_one_starts_and_stops_nothing()
    {
        var kept = Guid.NewGuid();
        var lagging = Guid.NewGuid();
        var core = Core();
        control.Answer(kept, () => Running(1));
        await core.EnsureAsync(Set(2, (kept, 1)));
        await control.Calls(1);

        var answer = await core.EnsureAsync(Set(1, (lagging, 1)));

        answer.Generation.Should().Be(2);
        answer.Instances.Select(instance => instance.InstanceId).Should().Equal(kept);
        control.Log.Should().Equal($"start:{kept}");
        store.Writes.Should().OnlyContain(state => state.Generation == 2);
    }

    [Fact]
    public async Task Every_change_of_state_stamps_a_later_observation_and_an_unchanged_state_keeps_its_stamp()
    {
        var id = Guid.NewGuid();
        var core = Core();
        await core.ResumeAsync(new SupervisorState());
        control.Hold(id, "start");
        var before = core.Observed().Stamp;

        await core.EnsureAsync(Set(2, (id, 1)));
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
        await first.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(1);
        await first.EnsureAsync(Set(2, (id, 1)));
        var late = first.Observed().Stamp;
        await first.CloseAsync(CancellationToken.None);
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
        await core.EnsureAsync(Set(1, (id, 1)));
        (await Operate(core, id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        await core.CloseAsync(CancellationToken.None);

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
        await core.EnsureAsync(Set(1, (id, 1)));
        (await Operate(core, id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        store.Hold();

        var stop = Operate(core, id, new InstanceOperation.Stop());
        await store.Entered;
        var close = core.CloseAsync(CancellationToken.None);
        store.Let();
        var answer = await stop.WaitAsync(Guard);
        await close.WaitAsync(Guard);

        answer.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.Unconfirmed);
        control.Log.Should().Equal($"start:{id}");
    }

    [Fact]
    public async Task A_set_that_dismisses_an_instance_during_its_start_stops_it_once_the_start_ends_and_an_older_set_cannot_revive_it()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Hold(id, "start");
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(2, (id, 1)));
        await control.Calls(1);

        await core.EnsureAsync(Set(3));
        control.Let(id, "start");
        await control.Calls(2);
        await core.EnsureAsync(Set(2, (id, 1)));

        control.Log.Should().Equal($"start:{id}", $"stop:{id}");
        (await Operate(core, id, new InstanceOperation.Stop())).Should().BeOfType<OperatorAnswer.Accepted>();
        core.Observed().Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_equal_generation_applies_nothing_new_and_still_retries_a_due_start()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData)));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance is { Phase: PersistedPhase.BackingOff, RetryAt: not null }));
        control.Answer(id, () => Running(1));

        await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(2);

        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task A_set_of_the_held_generation_that_lists_an_instance_the_supervisor_does_not_know_starts_it_and_one_that_omits_an_instance_stops_nothing()
    {
        var first = Guid.NewGuid();
        var later = Guid.NewGuid();
        var core = Core();
        control.Answer(first, () => Running(1));
        control.Answer(later, () => Running(1));
        await core.EnsureAsync(Set(2, (first, 1)));
        await Settled(core, first);

        await core.EnsureAsync(Set(2, (first, 1), (later, 1)));
        await control.Calls(3);
        var answer = await core.EnsureAsync(Set(2, (later, 1)));

        control.Log.Should().Contain([$"start:{first}", $"start:{later}"]).And.NotContain(entry => entry.StartsWith("stop:", StringComparison.Ordinal));
        answer.Instances.Select(instance => instance.InstanceId).Should().BeEquivalentTo([first, later]);
    }

    [Fact]
    public async Task A_back_off_waits_for_its_interval_on_the_clock()
    {
        var id = Guid.NewGuid();
        var core = Core();
        var failure = new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData));
        control.Answer(id, failure);
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance is { Attempts: 1, RetryAt: not null }));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance is { Attempts: 2, RetryAt: not null }));

        await core.EnsureAsync(Set(1, (id, 1)));
        clock.Advance(SupervisorTimings.EnsureInterval - TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        control.Log.Should().HaveCount(2);

        control.Answer(id, () => Running(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(3);

        control.Log.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_resumed_supervisor_starts_its_wanted_instances_and_keeps_a_stored_back_off()
    {
        var wanted = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        var retryAt = clock.GetUtcNow() + SupervisorTimings.EnsureInterval;
        var persisted = new SupervisorState
        {
            Generation = 7,
            Instances =
            [
                new PersistedInstance(wanted, PersistedWant.Wanted, Build(1), PersistedPhase.Idle, 0, null, 0, null, 7, 0, 0),
                new PersistedInstance(waiting, PersistedWant.Wanted, Build(1), PersistedPhase.BackingOff, 2, retryAt, 1, InstanceFaults.StartFailed, 7, 0, 0),
            ],
        };
        control.Answer(wanted, () => Running(1));
        var core = Core();

        await core.ResumeAsync(persisted);
        await control.Calls(1);
        var observed = core.Observed();

        control.Log.Should().Equal($"start:{wanted}");
        observed.Generation.Should().Be(7);
        observed.Instances.Single(instance => instance.InstanceId == waiting).State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task An_operator_reload_answers_when_the_reload_ends_and_a_reload_of_a_stopped_instance_is_refused()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        (await Operate(core, id, new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        control.Hold(id, "reload");

        var reload = Operate(core, id, new InstanceOperation.Reload());
        await control.Calls(2);
        reload.IsCompleted.Should().BeFalse();
        control.Let(id, "reload");
        var answer = await reload.WaitAsync(Guard);

        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        (await Operate(core, id, new InstanceOperation.Stop())).Should().BeOfType<OperatorAnswer.Accepted>();
        (await Operate(core, id, new InstanceOperation.Reload())).Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotRunning);
        (await Operate(core, Guid.NewGuid(), new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotEnabled);
    }

    [Fact]
    public async Task The_state_is_stored_before_any_effect_runs()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Hold(id, "start");
        store.Hold();

        var ensure = core.EnsureAsync(Set(1, (id, 1)));
        await store.Entered;
        store.Let();
        await ensure;
        await control.Calls(1);

        Order.Entries().Should().Equal("write", $"start:{id}");
    }

    [Fact]
    public async Task A_failed_write_adopts_nothing_and_launches_nothing_and_the_next_ensure_tries_again()
    {
        var kept = Guid.NewGuid();
        var refused = Guid.NewGuid();
        var core = Core();
        control.Answer(kept, () => Running(1));
        control.Answer(refused, () => Running(1));
        await core.EnsureAsync(Set(1, (kept, 1)));
        await Settled(core, kept);
        store.FailNext = true;

        var failed = () => core.EnsureAsync(Set(2, (refused, 1)));
        await failed.Should().ThrowAsync<IOException>();
        var held = core.Observed();
        await core.EnsureAsync(Set(2, (refused, 1)));
        await control.Calls(3);

        held.Generation.Should().Be(1);
        held.Instances.Select(instance => instance.InstanceId).Should().Equal(kept);
        control.Log.Should().BeEquivalentTo([$"start:{kept}", $"stop:{kept}", $"start:{refused}"]);
    }

    [Fact]
    public async Task An_operator_stop_that_cannot_be_stored_stops_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        await Operate(core, id, new InstanceOperation.Start());
        store.FailNext = true;

        var failed = () => Operate(core, id, new InstanceOperation.Stop());
        await failed.Should().ThrowAsync<IOException>();

        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        control.Log.Should().Equal($"start:{id}");
    }

    [Fact]
    public async Task An_operator_stop_older_than_the_held_generation_is_stale_and_changes_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(6, (id, 1)));
        await Operate(core, id, new InstanceOperation.Start());

        var answer = await core.OperateAsync(id, new InstanceOperation.Stop(), 5);

        answer.Should().BeOfType<OperatorAnswer.Stale>().Which.HeldGeneration.Should().Be(6);
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        control.Log.Should().Equal($"start:{id}");
    }

    [Fact]
    public async Task A_stop_holds_the_instance_until_a_newer_set_lists_it_again()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        await Operate(core, id, new InstanceOperation.Start());

        (await core.OperateAsync(id, new InstanceOperation.Stop(), 1)).Should().BeOfType<OperatorAnswer.Accepted>();
        var same = await core.EnsureAsync(Set(1, (id, 1)));
        var older = await core.EnsureAsync(Set(0, (id, 1)));
        var newer = await core.EnsureAsync(Set(2, (id, 1)));
        await control.Calls(3);

        same.Instances.Single().State.Should().BeOfType<InstanceState.Stopped>();
        older.Instances.Single().State.Should().BeOfType<InstanceState.Stopped>();
        newer.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        control.Log.Should().Equal($"start:{id}", $"stop:{id}", $"start:{id}");
    }

    [Fact]
    public async Task A_stale_stop_after_a_re_enable_does_not_stop_the_instance()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(6, (id, 1)));
        await Operate(core, id, new InstanceOperation.Start());

        var late = await core.OperateAsync(id, new InstanceOperation.Stop(), 5);
        var observed = await core.EnsureAsync(Set(6, (id, 1)));

        late.Should().BeOfType<OperatorAnswer.Stale>();
        observed.Instances.Single().State.Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task A_hung_start_leaves_the_instance_unknown_and_a_dismissal_stops_it_before_it_is_forgotten()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Overrun(id, "start");
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Unknown));

        var dismissed = await core.EnsureAsync(Set(2));
        await control.Calls(2);
        (await Operate(core, id, new InstanceOperation.Stop())).Should().BeOfType<OperatorAnswer.Accepted>();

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
        await core.EnsureAsync(Set(1, (id, 1)));
        await Operate(core, id, new InstanceOperation.Start());
        var incarnation = core.Observed().Instances.Single().Incarnation;

        var swept = await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(2);
        await Operate(core, id, new InstanceOperation.Start());

        swept.Instances.Single().State.Should().BeOfType<InstanceState.Running>();
        core.Observed().Instances.Single().Incarnation.Should().Be(incarnation);
        control.Log.Should().Equal($"start:{id}", $"start:{id}");
    }

    [Fact]
    public async Task A_reload_is_not_ordered_against_the_set_so_a_replica_one_entry_behind_can_still_reload()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(6, (id, 1)));
        await Operate(core, id, new InstanceOperation.Start());

        var reload = await core.OperateAsync(id, new InstanceOperation.Reload(), 5);
        var stop = await core.OperateAsync(id, new InstanceOperation.Stop(), 5);
        var start = await core.OperateAsync(id, new InstanceOperation.Start(), 5);

        reload.Should().BeOfType<OperatorAnswer.Accepted>();
        stop.Should().BeOfType<OperatorAnswer.Stale>();
        start.Should().BeOfType<OperatorAnswer.Stale>();
        control.Log.Should().Equal($"start:{id}", $"reload:{id}");
    }

    [Fact]
    public async Task An_ignored_older_set_is_warned_about_once_for_each_pair_of_generations()
    {
        var logs = new RecordingLoggerFactory();
        var core = Core(logs.CreateLogger("supervisor"));
        await core.EnsureAsync(Set(5));

        await core.EnsureAsync(Set(3));
        await core.EnsureAsync(Set(3));
        await core.EnsureAsync(Set(2));

        var warnings = logs.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();
        warnings.Should().HaveCount(2);
        warnings[0].Should().Contain("3").And.Contain("5");
        warnings[1].Should().Contain("2").And.Contain("5");
    }

    [Fact]
    public async Task An_unreadable_secret_backs_off_and_is_tried_again_at_the_sweep()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.SecretsUnreadable, "The key ring cannot read them.", NoData)));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance is { Phase: PersistedPhase.BackingOff, RetryAt: not null }));
        control.Answer(id, () => Running(1));

        var swept = await core.EnsureAsync(Set(1, (id, 1)));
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
            Generation = 3,
            Instances = [new PersistedInstance(id, PersistedWant.Wanted, Build(1), PersistedPhase.Unknown, 2, retryAt, 1, null, 3, 0, 0)],
        };
        control.Answer(id, () => Running(1));
        var core = Core();

        await core.ResumeAsync(persisted);
        await control.Calls(1);
        var early = await core.EnsureAsync(Set(3, (id, 1)));

        control.Log.Should().Equal($"stop:{id}");
        early.Instances.Single().State.Should().NotBeOfType<InstanceState.Starting>();
    }

    [Fact]
    public async Task A_start_under_way_when_the_supervisor_died_counts_as_a_failed_attempt_of_the_next_supervisor()
    {
        var id = Guid.NewGuid();
        await RetryUnderWayAsync(id);

        var next = Core();
        await next.ResumeAsync(store.Writes[^1]);
        var resumed = await next.EnsureAsync(Set(1, (id, 1)));
        clock.Advance(SupervisorTimings.EnsureInterval - TimeSpan.FromSeconds(1));
        var early = await next.EnsureAsync(Set(1, (id, 1)));
        clock.Advance(TimeSpan.FromSeconds(1));
        var due = await next.EnsureAsync(Set(1, (id, 1)));

        resumed.Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
        early.Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
        due.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
    }

    [Fact]
    public async Task A_first_start_that_ended_the_supervisor_is_tried_again_at_once_and_then_after_an_interval()
    {
        var id = Guid.NewGuid();
        control.Hold(id, "start");
        await Core().EnsureAsync(Set(1, (id, 1)));

        var second = Core();
        await second.ResumeAsync(store.Writes[^1]);
        var third = Core();
        await third.ResumeAsync(store.Writes[^1]);

        second.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        third.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_reload_under_way_when_the_supervisor_died_counts_as_a_failed_start()
    {
        var id = Guid.NewGuid();
        var dying = Core();
        control.Answer(id, () => Running(1));
        await dying.EnsureAsync(Set(1, (id, 1)));
        await Settled(dying, id);
        control.Hold(id, "reload");
        await dying.EnsureAsync(Set(2, (id, 2)));
        control.Hold(id, "start");

        var second = Core();
        await second.ResumeAsync(store.Writes[^1]);
        var third = Core();
        await third.ResumeAsync(store.Writes[^1]);

        second.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        third.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_newer_configuration_ends_the_back_off_of_a_start_that_ended_the_supervisor()
    {
        var id = Guid.NewGuid();
        await RetryUnderWayAsync(id);
        var next = Core();
        await next.ResumeAsync(store.Writes[^1]);

        var answer = await next.EnsureAsync(Set(2, (id, 2)));

        answer.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
    }

    [Fact]
    public async Task A_start_under_way_when_the_supervisor_closes_is_sent_again_at_once_and_keeps_only_its_earlier_failures()
    {
        var id = Guid.NewGuid();
        var closing = await RetryUnderWayAsync(id);
        await closing.CloseAsync(CancellationToken.None);

        var next = Core();
        await next.ResumeAsync(store.Writes[^1]);
        var resumed = next.Observed();
        control.Let(id, "start");
        await store.WhenWritten(state => state is { Epoch: > 0 } && state.Instances.Any(instance => instance is { Attempts: 2, RetryAt: not null }));
        clock.Advance(SupervisorTimings.EnsureInterval);
        var due = await next.EnsureAsync(Set(1, (id, 1)));

        resumed.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        due.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
    }

    [Fact]
    public async Task A_supervisor_that_cannot_store_its_close_still_closes_and_leaves_the_start_counted()
    {
        var id = Guid.NewGuid();
        var closing = await RetryUnderWayAsync(id);
        store.FailNext = true;

        await closing.CloseAsync(CancellationToken.None);
        var next = Core();
        await next.ResumeAsync(store.Writes[^1]);

        next.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_supervisor_that_could_not_store_its_resumption_leaves_the_start_counted_when_it_closes()
    {
        var id = Guid.NewGuid();
        await RetryUnderWayAsync(id);
        var persisted = store.Writes[^1];
        var writes = store.Writes.Count;
        var refused = Core();
        store.FailNext = true;
        await refused.Invoking(core => core.ResumeAsync(persisted)).Should().ThrowAsync<IOException>();

        await refused.CloseAsync(CancellationToken.None);

        store.Writes.Should().HaveCount(writes);
    }

    [Fact]
    public async Task A_closed_supervisor_stores_nothing_more()
    {
        var id = Guid.NewGuid();
        var core = await RetryUnderWayAsync(id);
        await core.CloseAsync(CancellationToken.None);
        var writes = store.Writes.Count;

        await core.EnsureAsync(Set(2, (id, 2)));

        store.Writes.Should().HaveCount(writes);
    }

    [Fact]
    public async Task A_sweep_and_a_close_of_a_supervisor_whose_instances_run_store_nothing()
    {
        var id = Guid.NewGuid();
        var core = Core();
        control.Answer(id, () => Running(1));
        await core.EnsureAsync(Set(1, (id, 1)));
        await Settled(core, id);
        await store.WhenWritten(state => state.Instances.Any(instance => instance.Phase == PersistedPhase.Idle));
        var writes = store.Writes.Count;

        await core.EnsureAsync(Set(1, (id, 1)));
        await Settled(core, id);
        await core.EnsureAsync(Set(1, (id, 1)));
        await core.CloseAsync(CancellationToken.None);

        store.Writes.Should().HaveCount(writes);
    }

    private async Task<SupervisorCore> RetryUnderWayAsync(Guid id)
    {
        var core = Core();
        control.Answer(id, new InstanceState.Failed(new Fault(InstanceFaults.StartFailed, "It broke.", NoData)));
        await core.EnsureAsync(Set(1, (id, 1)));
        await store.WhenWritten(state => state.Instances.Any(instance => instance is { Attempts: 1, RetryAt: not null }));
        control.Hold(id, "start");
        await core.EnsureAsync(Set(1, (id, 1)));
        await control.Calls(2);
        return core;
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

        public void Clear()
        {
            lock (gate)
            {
                entries.Clear();
            }
        }
    }

    private sealed class RecordingStore : ISupervisorStore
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
                Order.Add("write");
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

    private sealed class ScriptedControl : IInstanceControl
    {
        private readonly object gate = new();
        private readonly List<string> log = [];
        private readonly Dictionary<Guid, Func<InstanceState>> answers = [];
        private readonly Dictionary<(Guid, string), TaskCompletionSource> holds = [];
        private readonly HashSet<(Guid, string)> overruns = [];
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

        public Task<InstanceState> StartAsync(Guid instanceId, InstanceBuild build, long generation) => StepAsync(instanceId, "start");

        public Task<InstanceState> ReloadAsync(Guid instanceId, InstanceBuild build, long generation) => StepAsync(instanceId, "reload");

        public Task<InstanceState> StopAsync(Guid instanceId) => StepAsync(instanceId, "stop");

        private async Task<InstanceState> StepAsync(Guid instanceId, string step)
        {
            TaskCompletionSource? hold;
            lock (gate)
            {
                log.Add($"{step}:{instanceId}");
                Order.Add($"{step}:{instanceId}");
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
                return overruns.Contains((instanceId, step))
                    ? throw new TimeoutException("The call overran.")
                    : step == "stop" ? new InstanceState.Stopped() : answers[instanceId]();
            }
        }
    }
}
