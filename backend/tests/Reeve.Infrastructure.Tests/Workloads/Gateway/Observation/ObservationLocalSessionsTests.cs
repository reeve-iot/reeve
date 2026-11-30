using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationLocalSessionsTests
{
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private readonly ManualClock _clock = new(DateTimeOffset.UnixEpoch);

    private ObservationLocalSessions Sessions() => new(_clock);

    [Fact]
    public void An_instance_nobody_entered_is_not_live_and_produced_nothing()
    {
        var sessions = Sessions();

        sessions.IsLive(Instance).Should().BeFalse();
        sessions.Produced(Instance, Guid.NewGuid()).Should().BeFalse();
    }

    [Fact]
    public void An_entered_session_is_live_until_its_lease_is_disposed()
    {
        var sessions = Sessions();
        var session = Guid.NewGuid();

        var lease = sessions.Enter(Instance, session);

        sessions.IsLive(Instance).Should().BeTrue();
        sessions.IsLive(Other).Should().BeFalse("only the instance that was entered is live");
        lease.Dispose();
        sessions.IsLive(Instance).Should().BeFalse();
    }

    [Fact]
    public void A_lease_disposed_twice_does_not_release_another_session_of_the_instance()
    {
        var sessions = Sessions();
        var first = sessions.Enter(Instance, Guid.NewGuid());
        var second = sessions.Enter(Instance, Guid.NewGuid());

        first.Dispose();
        first.Dispose();

        sessions.IsLive(Instance).Should().BeTrue("the second session never left");
        second.Dispose();
        sessions.IsLive(Instance).Should().BeFalse();
    }

    [Fact]
    public void A_same_replica_supersede_keeps_the_instance_live_while_the_old_loop_is_still_inside()
    {
        var sessions = Sessions();
        var old = sessions.Enter(Instance, Guid.NewGuid());

        var fresh = sessions.Enter(Instance, Guid.NewGuid());

        sessions.IsLive(Instance).Should().BeTrue();
        old.Dispose();
        sessions.IsLive(Instance).Should().BeTrue("the new session is live");
        fresh.Dispose();
        sessions.IsLive(Instance).Should().BeFalse();
    }

    [Fact]
    public async Task Waiting_for_old_loops_completes_at_once_when_the_instance_has_none()
    {
        var sessions = Sessions();
        var mine = Guid.NewGuid();

        var untouched = sessions.WhenOldLoopsExitedAsync(Instance, mine, CancellationToken.None);
        using var lease = sessions.Enter(Instance, mine);
        var onlyMine = sessions.WhenOldLoopsExitedAsync(Instance, mine, CancellationToken.None);

        untouched.IsCompletedSuccessfully.Should().BeTrue();
        onlyMine.IsCompletedSuccessfully.Should().BeTrue("the only live session is the one excepted");
        await Task.WhenAll(untouched, onlyMine);
        sessions.PendingWaiters.Should().Be(0);
    }

    [Fact]
    public async Task Waiting_for_old_loops_completes_only_after_the_older_lease_is_disposed()
    {
        var sessions = Sessions();
        var older = sessions.Enter(Instance, Guid.NewGuid());
        var oldest = sessions.Enter(Instance, Guid.NewGuid());
        var mine = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, mine);

        var waiting = sessions.WhenOldLoopsExitedAsync(Instance, mine, CancellationToken.None);

        waiting.IsCompleted.Should().BeFalse();
        older.Dispose();
        waiting.IsCompleted.Should().BeFalse("one older loop is still inside");
        oldest.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        sessions.PendingWaiters.Should().Be(0);
    }

    [Fact]
    public async Task Waiting_for_old_loops_of_one_instance_ignores_another_instances_loops()
    {
        var sessions = Sessions();
        using var elsewhere = sessions.Enter(Other, Guid.NewGuid());
        var mine = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, mine);

        await sessions.WhenOldLoopsExitedAsync(Instance, mine, CancellationToken.None);
    }

    [Fact]
    public async Task A_cancelled_wait_ends_without_leaving_a_waiter_behind()
    {
        var sessions = Sessions();
        var older = sessions.Enter(Instance, Guid.NewGuid());
        var mine = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, mine);
        using var cts = new CancellationTokenSource();

        var waiting = sessions.WhenOldLoopsExitedAsync(Instance, mine, cts.Token);
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        sessions.PendingWaiters.Should().Be(0);
        older.Dispose();
        await sessions.WhenOldLoopsExitedAsync(Instance, mine, CancellationToken.None);
    }

    [Fact]
    public async Task A_wait_on_a_token_that_is_already_cancelled_never_registers()
    {
        var sessions = Sessions();
        using var older = sessions.Enter(Instance, Guid.NewGuid());
        var mine = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, mine);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => sessions.WhenOldLoopsExitedAsync(Instance, mine, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        sessions.PendingWaiters.Should().Be(0);
    }

    [Fact]
    public void Produced_stays_true_after_the_session_ended()
    {
        var sessions = Sessions();
        var session = Guid.NewGuid();

        sessions.Enter(Instance, session).Dispose();

        sessions.Produced(Instance, session).Should().BeTrue();
        sessions.Produced(Instance, Guid.NewGuid()).Should().BeFalse();
        sessions.Produced(Other, session).Should().BeFalse("sessions are produced for one instance");
    }

    [Fact]
    public void Forget_empties_the_produced_set_of_one_instance_and_keeps_its_live_sessions()
    {
        var sessions = Sessions();
        var ended = Guid.NewGuid();
        sessions.Enter(Instance, ended).Dispose();
        var live = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, live);
        var elsewhere = Guid.NewGuid();
        sessions.Enter(Other, elsewhere).Dispose();

        sessions.Forget(Instance);

        sessions.Produced(Instance, ended).Should().BeFalse();
        sessions.Produced(Instance, live).Should()
            .BeTrue("a live session dispatches its own frames, so the reader must never hand them back to it");
        sessions.IsLive(Instance).Should().BeTrue("forgetting what was produced does not end a session");
        sessions.Produced(Other, elsewhere).Should().BeTrue();
    }

    [Fact]
    public void Forget_keeps_the_session_whose_drain_window_is_open_and_then_every_live_one()
    {
        var sessions = Sessions();
        var ended = Guid.NewGuid();
        sessions.Enter(Instance, ended).Dispose();
        var owner = Guid.NewGuid();
        var window = sessions.OpenDrainWindow(Instance, owner);
        var lease = sessions.Enter(Instance, owner);

        sessions.Forget(Instance);

        sessions.Produced(Instance, ended).Should().BeFalse();
        sessions.Produced(Instance, owner).Should().BeTrue("a new owner still draining has dispatched nothing a restore could undo");

        window.Dispose();
        sessions.Forget(Instance);

        sessions.Produced(Instance, owner).Should().BeTrue("a live owner is never forgotten, window or not");

        lease.Dispose();
        sessions.Forget(Instance);

        sessions.Produced(Instance, owner).Should().BeFalse("once it has ended it is forgotten like any other");
    }

    [Fact]
    public void A_restore_is_allowed_beside_nothing_but_a_new_owner_whose_window_is_still_unbound()
    {
        var sessions = Sessions();
        sessions.MayRestore(Instance).Should().BeTrue("nothing is live");
        var older = sessions.Enter(Instance, Guid.NewGuid());
        sessions.MayRestore(Instance).Should().BeFalse("a live loop may be inside the plugin");

        var owner = Guid.NewGuid();
        var window = sessions.OpenDrainWindow(Instance, owner);
        using var lease = sessions.Enter(Instance, owner);
        sessions.MayDeliver(Instance).Should().BeTrue();
        sessions.MayRestore(Instance).Should().BeFalse("the older loop has not exited yet");

        older.Dispose();
        sessions.MayRestore(Instance).Should().BeTrue("the new owner still holds every frame back");

        window.Bind(StreamId.Zero);
        sessions.MayRestore(Instance).Should().BeFalse("a bound window is a drain's to decide");
        window.Dispose();
        sessions.MayRestore(Instance).Should().BeFalse("its frames now reach the sink");
    }

    [Fact]
    public void A_hole_hands_back_a_sessions_frames_from_its_lowest_q_onward_and_nothing_before()
    {
        var sessions = Sessions();
        var session = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, session);

        sessions.ReportHole(Instance, session, 5);
        sessions.ReportHole(Instance, session, 7);

        sessions.Produced(Instance, session, 4).Should().BeTrue();
        sessions.Produced(Instance, session, 5).Should().BeFalse();
        sessions.Produced(Instance, session, 9).Should().BeFalse();
        sessions.Produced(Instance, session).Should().BeTrue("the session itself is still this process's");

        sessions.ReportHole(Instance, session, 3);
        sessions.Produced(Instance, session, 4).Should().BeFalse("the lowest hole stands");
        sessions.ReportHole(Other, session, 1);
        sessions.Produced(Other, session, 1).Should().BeFalse("a session never entered for an instance is not its own");
    }

    [Fact]
    public void Only_the_last_sixteen_sessions_of_an_instance_are_remembered()
    {
        var sessions = Sessions();
        var produced = Enumerable.Range(0, ObservationLocalSessions.ProducedLimit + 4).Select(_ => Guid.NewGuid()).ToList();

        foreach (var session in produced) sessions.Enter(Instance, session).Dispose();

        produced.Take(4).Should().NotBeEmpty().And.OnlyContain(s => !sessions.Produced(Instance, s), "the oldest are forgotten first");
        produced.Skip(4).Should().NotBeEmpty().And.OnlyContain(s => sessions.Produced(Instance, s));
    }

    [Fact]
    public void A_live_session_is_never_forgotten_to_make_room_for_a_newer_one()
    {
        var sessions = Sessions();
        var live = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, live);
        var ended = Enumerable.Range(0, ObservationLocalSessions.ProducedLimit).Select(_ => Guid.NewGuid()).ToList();

        foreach (var session in ended) sessions.Enter(Instance, session).Dispose();

        sessions.Produced(Instance, live).Should().BeTrue("the oldest session is the live one and its entries are its own");
        sessions.Produced(Instance, ended[0]).Should().BeFalse("the oldest ended session made the room instead");
        ended.Skip(1).Should().NotBeEmpty().And.OnlyContain(s => sessions.Produced(Instance, s));
    }

    [Fact]
    public void Entering_one_session_twice_remembers_it_once()
    {
        var sessions = Sessions();
        var session = Guid.NewGuid();
        var others = Enumerable.Range(0, ObservationLocalSessions.ProducedLimit - 1).Select(_ => Guid.NewGuid()).ToList();

        sessions.Enter(Instance, session).Dispose();
        sessions.Enter(Instance, session).Dispose();
        foreach (var other in others) sessions.Enter(Instance, other).Dispose();

        sessions.Produced(Instance, session).Should().BeTrue();
        others.Should().NotBeEmpty().And.OnlyContain(s => sessions.Produced(Instance, s));
    }

    [Fact]
    public void An_instance_dormant_for_an_hour_is_dropped_by_a_later_enter()
    {
        var sessions = Sessions();
        var dormant = Guid.NewGuid();
        sessions.Enter(Instance, dormant).Dispose();

        _clock.Now += ObservationLocalSessions.DormantAfter + TimeSpan.FromSeconds(1);
        sessions.Enter(Other, Guid.NewGuid()).Dispose();

        sessions.Produced(Instance, dormant).Should().BeFalse();
        sessions.TrackedInstances.Should().Be(1);
    }

    [Fact]
    public void An_instance_with_a_live_session_is_never_dropped_however_long_it_ran()
    {
        var sessions = Sessions();
        var session = Guid.NewGuid();
        using var lease = sessions.Enter(Instance, session);

        _clock.Now += ObservationLocalSessions.DormantAfter * 3;
        sessions.Enter(Other, Guid.NewGuid()).Dispose();

        sessions.Produced(Instance, session).Should().BeTrue();
        sessions.IsLive(Instance).Should().BeTrue();
        sessions.TrackedInstances.Should().Be(2);
    }

    [Fact]
    public void An_instance_that_kept_producing_is_not_dormant()
    {
        var sessions = Sessions();
        var first = Guid.NewGuid();
        sessions.Enter(Instance, first).Dispose();

        _clock.Now += ObservationLocalSessions.DormantAfter - TimeSpan.FromMinutes(1);
        var second = Guid.NewGuid();
        sessions.Enter(Instance, second).Dispose();
        _clock.Now += ObservationLocalSessions.DormantAfter - TimeSpan.FromMinutes(1);
        sessions.Enter(Other, Guid.NewGuid()).Dispose();

        sessions.Produced(Instance, first).Should().BeTrue();
        sessions.Produced(Instance, second).Should().BeTrue();
    }

    [Fact]
    public async Task A_pending_wait_still_completes_after_a_dormancy_sweep_ran()
    {
        var sessions = Sessions();
        var older = sessions.Enter(Instance, Guid.NewGuid());
        var mine = Guid.NewGuid();
        var lease = sessions.Enter(Instance, mine);
        var waiting = sessions.WhenOldLoopsExitedAsync(Instance, mine, CancellationToken.None);
        lease.Dispose();

        _clock.Now += ObservationLocalSessions.DormantAfter * 3;
        sessions.Enter(Other, Guid.NewGuid()).Dispose();
        older.Dispose();

        await waiting.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
