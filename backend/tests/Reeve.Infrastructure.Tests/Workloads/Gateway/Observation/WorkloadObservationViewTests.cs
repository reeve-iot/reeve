using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class WorkloadObservationViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private const string ModuleId = "acme.test";
    private const string WorkloadId = "wl-1";

    [Fact]
    public async Task A_live_local_session_makes_the_view_local_however_the_reader_stands()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Local);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(4)));

        var freshness = await h.View().GetFreshnessAsync(h.Instance);

        freshness.Availability.Should().Be(ObservationAvailability.Local);
        freshness.BehindOwner.Should().BeNull("a replica that holds the session is not behind anyone");
        freshness.Complete.Should().BeTrue("nothing recorded this owner as unable to vouch for its view");
    }

    [Fact]
    public async Task A_followed_instance_the_reader_replicates_reports_its_lag_and_completeness()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(3), complete: false));

        var freshness = await h.View().GetFreshnessAsync(h.Instance);

        freshness.Availability.Should().Be(ObservationAvailability.Replicated);
        freshness.BehindOwner.Should().Be(TimeSpan.FromSeconds(3));
        freshness.Complete.Should().BeFalse("the reader knows an observation of this instance is missing");
        freshness.OwnerPaused.Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_the_reader_cannot_follow_is_unavailable_although_the_instance_is_followed()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(new ObservationReaderView(
            new ObservationReaderStatus(ObservationAvailability.Unavailable, false, null, h.Cursor(hwQ: 7, paused: "oom"), Now,
                null, null, default),
            Guid.NewGuid(), 2, new ObservationPosition(Guid.NewGuid(), 2)));

        var freshness = await h.View().GetFreshnessAsync(h.Instance);

        freshness.Availability.Should().Be(ObservationAvailability.Unavailable);
        freshness.Complete.Should().BeFalse();
        freshness.BehindOwner.Should().BeNull("a view that is not replicated has no lag to report");
        freshness.OwnerPaused.Should().BeTrue("what the owner's cursor said is still worth telling");
    }

    [Fact]
    public async Task An_instance_this_replica_follows_no_observations_of_is_unavailable_and_reads_nothing()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);

        var freshness = await h.View().GetFreshnessAsync(h.Instance);

        freshness.Should().Be(new ObservationFreshness(ObservationAvailability.Unavailable, false, null, false));
        h.Store.ReceivedCalls().Should().BeEmpty("there is no owner to read a cursor for");
    }

    [Fact]
    public async Task An_instance_of_another_plugin_is_unavailable_and_is_never_looked_up()
    {
        var h = new Harness();
        var someone_elses = Guid.NewGuid();
        h.Locality(WorkloadSessionLocality.Local);

        var freshness = await h.View().GetFreshnessAsync(someone_elses);
        var caught = await h.View().CatchUpAsync(someone_elses, TimeSpan.FromMinutes(5));
        await h.View().RequestCheckpointAsync(someone_elses);

        freshness.Availability.Should().Be(ObservationAvailability.Unavailable);
        caught.Availability.Should().Be(ObservationAvailability.Unavailable);
        await h.Sessions.DidNotReceive().GetLocalityAsync(someone_elses, Arg.Any<CancellationToken>());
        h.Readers.ReceivedCalls().Should().BeEmpty("an instance the caller does not own is never followed up");
        h.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkloadSessionLocality.Local, ObservationAvailability.Local)]
    [InlineData(WorkloadSessionLocality.Remote, ObservationAvailability.Unavailable)]
    [InlineData(WorkloadSessionLocality.NoSession, ObservationAvailability.Unavailable)]
    public async Task A_single_replica_is_local_or_unavailable_and_reaches_no_store(
        WorkloadSessionLocality locality, ObservationAvailability expected)
    {
        var h = new Harness(multiReplica: false);
        h.Locality(locality);

        var freshness = await h.View().GetFreshnessAsync(h.Instance);
        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));
        await h.View().RequestCheckpointAsync(h.Instance);

        freshness.Availability.Should().Be(expected);
        caught.Availability.Should().Be(expected);
        freshness.BehindOwner.Should().BeNull();
        h.Store.ReceivedCalls().Should().BeEmpty("a single replica replicates nothing, so it reads and hints nothing");
        h.Readers.ReceivedCalls().Should().BeEmpty("a single replica runs no reader to ask");
    }

    [Fact]
    public async Task A_single_copy_owner_is_local_and_complete_while_another_backend_holds_the_session()
    {
        var h = new Harness();
        h.SingleCopy = owner => owner == h.Plugin;
        h.Locality(WorkloadSessionLocality.Remote);

        var freshness = await h.View().GetFreshnessAsync(h.Instance);
        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));

        freshness.Should().Be(new ObservationFreshness(ObservationAvailability.Local, true, null, false));
        caught.Should().Be(freshness);
        h.Store.ReceivedCalls().Should().BeEmpty("the frames arrive live, so no cursor is read");
    }

    [Theory]
    [InlineData(WorkloadSessionLocality.NoSession)]
    [InlineData(WorkloadSessionLocality.Unknown)]
    public async Task A_single_copy_owner_is_unavailable_while_no_backend_is_known_to_hold_the_session(WorkloadSessionLocality locality)
    {
        var h = new Harness { SingleCopy = _ => true };
        h.Locality(locality);

        (await h.View().GetFreshnessAsync(h.Instance)).Should().Be(WorkloadObservationView.Nothing);
    }

    [Fact]
    public async Task An_owner_that_is_not_a_single_copy_stays_unavailable_while_another_backend_holds_the_session()
    {
        var h = new Harness { SingleCopy = _ => false };
        h.Locality(WorkloadSessionLocality.Remote);

        (await h.View().GetFreshnessAsync(h.Instance)).Should().Be(WorkloadObservationView.Nothing);
    }

    [Fact]
    public async Task The_single_copy_question_is_asked_about_the_owner_and_only_for_a_session_another_backend_holds()
    {
        var asked = new List<Guid>();
        var h = new Harness { SingleCopy = owner => { asked.Add(owner); return true; } };
        h.Locality(WorkloadSessionLocality.Local);
        await h.View().GetFreshnessAsync(h.Instance);
        asked.Should().BeEmpty("a local session needs no answer");

        h.Locality(WorkloadSessionLocality.Remote);
        await h.View().GetFreshnessAsync(h.Instance);

        asked.Should().Equal(h.Plugin);
    }

    [Fact]
    public async Task A_local_owner_that_cannot_vouch_for_its_own_view_reports_it_incomplete()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Local);
        var complete = false;
        using var session = h.LocalSessions.Enter(h.Instance, h.LastSession);
        h.LocalSessions.TrackOwner(h.Instance, h.LastSession,
            () => new ObservationOwnerReport(h.Instance, "wl-1", complete, null));

        (await h.View().GetFreshnessAsync(h.Instance)).Complete.Should().BeFalse();

        complete = true;

        (await h.View().GetFreshnessAsync(h.Instance)).Complete.Should().BeTrue("the owner vouches for its view again");
    }

    [Fact]
    public async Task No_failure_of_anything_the_view_asks_ever_reaches_the_plugin()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1)));
        h.Store.ReadCursorsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Redis is gone"));
        h.Store.RequestCheckpointAsync(Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Redis is gone"));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));
        await h.View().RequestCheckpointAsync(h.Instance);

        caught.Availability.Should().Be(ObservationAvailability.Replicated, "the cursor read failed, not the view itself");
    }

    [Fact]
    public async Task A_repository_or_registry_that_throws_leaves_every_member_answering_unavailable()
    {
        var h = new Harness();
        h.Instances.ListByPluginInstanceAsync(h.Plugin, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the database is gone"));

        (await h.View().GetFreshnessAsync(h.Instance)).Availability.Should().Be(ObservationAvailability.Unavailable);
        (await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5))).Availability
            .Should().Be(ObservationAvailability.Unavailable);
        await h.View().RequestCheckpointAsync(h.Instance);

        var broken = new Harness();
        broken.Sessions.GetLocalityAsync(broken.Instance, Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("presence is gone"));

        (await broken.View().GetFreshnessAsync(broken.Instance)).Availability
            .Should().Be(ObservationAvailability.Unavailable);
    }

    [Fact]
    public async Task Calls_asked_at_once_share_one_read_of_the_callers_instances()
    {
        var h = new Harness();
        var listed = new TaskCompletionSource<IReadOnlyList<WorkloadInstance>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Instances.ListByPluginInstanceAsync(h.Plugin, Arg.Any<CancellationToken>()).Returns(listed.Task);
        var view = h.View();

        var asked = Enumerable.Range(0, 3).Select(_ => view.GetFreshnessAsync(h.Instance).AsTask()).ToList();
        listed.SetResult([WorkloadInstance.Create(h.Instance, h.Plugin, ModuleId, WorkloadId, DateTimeOffset.UnixEpoch)]);
        var answers = await Task.WhenAll(asked).WaitAsync(TimeSpan.FromSeconds(20));

        answers.Should().NotBeEmpty().And.OnlyContain(a => a.Availability == ObservationAvailability.Unavailable);
        await h.Instances.Received(1).ListByPluginInstanceAsync(h.Plugin, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_caller_that_gives_up_on_a_slow_read_of_its_instances_leaves_the_read_to_the_next_caller()
    {
        var h = new Harness();
        var listed = new TaskCompletionSource<IReadOnlyList<WorkloadInstance>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Instances.ListByPluginInstanceAsync(h.Plugin, Arg.Any<CancellationToken>()).Returns(listed.Task);
        h.Locality(WorkloadSessionLocality.Local);
        var view = h.View();
        using var giveUp = new CancellationTokenSource();

        var first = view.GetFreshnessAsync(h.Instance, giveUp.Token).AsTask();
        await giveUp.CancelAsync();
        (await first.WaitAsync(TimeSpan.FromSeconds(20))).Availability.Should().Be(ObservationAvailability.Unavailable);
        listed.SetResult([WorkloadInstance.Create(h.Instance, h.Plugin, ModuleId, WorkloadId, DateTimeOffset.UnixEpoch)]);

        (await view.GetFreshnessAsync(h.Instance)).Availability.Should().Be(ObservationAvailability.Local);
    }

    [Fact]
    public async Task A_paused_owner_ends_a_catch_up_without_waiting_for_it()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(2)), lastQ: 2);
        h.CursorRead(h.Cursor(hwQ: 7, paused: "oom"), TimeSpan.FromSeconds(9));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));

        caught.OwnerPaused.Should().BeTrue();
        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.BehindOwner.Should().Be(TimeSpan.FromSeconds(9), "the lag comes from the cursor the catch-up read");
        await h.Readers.DidNotReceive().PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_whose_status_already_reached_the_cursor_asks_for_no_poll()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1)), lastQ: 7);
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue();
        caught.BehindOwner.Should().Be(TimeSpan.FromSeconds(1));
        await h.Readers.DidNotReceive().PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_a_reader_has_applied_but_not_published_asks_for_one_poll_that_publishes_it()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        var start = Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1));
        var current = Harness.Stale(start, read: 7, published: 2, live: 7);
        h.Readers.Find(h.Instance).Returns(_ => current);
        h.Readers.PollNowAsync(h.Instance, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            current = Harness.Behind(start, 7, 7);
            return Task.FromResult(true);
        });
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue("the status the answer is built from was published at the cursor");
        await h.Readers.Received(1).PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_whose_poll_did_not_publish_ends_at_once_and_is_not_complete()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        var start = Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1));
        h.Readers.Find(h.Instance).Returns(Harness.Stale(start, read: 7, published: 2, live: 7));
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));
        h.Readers.PollNowAsync(h.Instance, Arg.Any<CancellationToken>()).Returns(false);

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("no published status reached the cursor");
        await h.Readers.Received(1).PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_answers_complete_only_when_the_status_it_reads_is_complete()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1), complete: false), lastQ: 7);
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5));

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the status reached the cursor and says it is incomplete");
    }

    [Fact]
    public async Task A_catch_up_with_no_time_answers_the_status_when_nothing_is_outstanding_and_asks_for_no_poll()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1)), lastQ: 7);
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.Zero);

        caught.Complete.Should().BeTrue();
        await h.Readers.DidNotReceive().PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_with_no_time_over_unapplied_frames_is_not_complete()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1)), lastQ: 2);
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.Zero);

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse();
        await h.Readers.DidNotReceive().PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_polls_until_the_reader_has_read_the_q_and_then_waits_for_it_to_be_applied()
    {
        var time = new ObservedTimeProvider();
        var h = new Harness(time: time);
        h.Locality(WorkloadSessionLocality.Remote);
        var start = Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1));
        var current = Harness.Behind(start, 2, 2);
        h.Readers.Find(h.Instance).Returns(_ => current);
        h.Readers.PollNowAsync(h.Instance, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            current = current.LastQ < 7 ? Harness.Behind(start, 7, 2)
                : current.LiveApplied.Q >= 7 ? Harness.Behind(start, 7, 7)
                : current;
            return Task.FromResult(true);
        });
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(1));

        var catchUp = h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5)).AsTask();
        await time.WaitForTimerAsync(WorkloadObservationView.CatchUpNudge).GuardedAsync("the catch-up to look again");
        catchUp.IsCompleted.Should().BeFalse("the reader holds the frames but the plugin has not applied them");
        await h.Readers.Received(1).PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
        current = Harness.Stale(start, read: 7, published: 2, live: 7);
        time.Advance(WorkloadObservationView.CatchUpNudge);
        var caught = await catchUp.GuardedAsync("the catch-up to answer once the frames are applied");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue();
        await h.Readers.Received(2).PollNowAsync(h.Instance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_catch_up_that_runs_out_of_time_reports_what_the_reader_has_instead_of_throwing()
    {
        var time = new ObservedTimeProvider();
        var h = new Harness(time: time);
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1)), lastQ: 2);
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(6));
        h.Readers.PollNowAsync(h.Instance, Arg.Any<CancellationToken>()).Returns(true);

        var catching = h.View().CatchUpAsync(h.Instance, TimeSpan.FromSeconds(1)).AsTask();
        await time.WaitForTimerAsync(WorkloadObservationView.CatchUpNudge).GuardedAsync("the catch-up to look again");
        time.Advance(TimeSpan.FromSeconds(1));
        var caught = await catching.GuardedAsync("the catch-up to answer at its timeout");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.BehindOwner.Should().Be(TimeSpan.FromSeconds(6), "a timed-out catch-up still says how far behind it is");
        caught.Complete.Should().BeFalse("the wait ended before the plugin had applied what the owner had assigned");
    }

    [Fact]
    public async Task A_catch_up_the_caller_cancels_reports_what_the_reader_has()
    {
        var h = new Harness();
        h.Locality(WorkloadSessionLocality.Remote);
        h.Reader(Replicated(h.Cursor(hwQ: 7), behind: TimeSpan.FromSeconds(1)), lastQ: 2);
        h.CursorRead(h.Cursor(hwQ: 7), TimeSpan.FromSeconds(6));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var caught = await h.View().CatchUpAsync(h.Instance, TimeSpan.FromMinutes(5), cancelled.Token);

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task The_checkpoint_hint_carries_the_interval_the_owner_honours()
    {
        var h = new Harness();

        await h.View().RequestCheckpointAsync(h.Instance);

        await h.Store.Received(1).RequestCheckpointAsync(h.Instance, ObservationCheckpointer.HintInterval,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_view_read_long_after_its_reader_polled_reports_that_age_on_top_of_the_owners_lag()
    {
        var clock = new StepClock();
        var h = new Harness(time: clock);
        h.Locality(WorkloadSessionLocality.Remote);
        var cursor = h.Cursor(hwQ: 7);
        h.Reader(Replicated(cursor, TimeSpan.FromSeconds(1), polledAt: clock.GetTimestamp()));
        clock.Advance(TimeSpan.FromSeconds(4));

        var freshness = await h.View().GetFreshnessAsync(h.Instance);

        freshness.BehindOwner.Should().Be(TimeSpan.FromSeconds(5),
            "the owner was a second ahead when the round read it, and that was four seconds ago");
    }

    private sealed class StepClock : TimeProvider
    {
        private long _now = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    private static ObservationReaderView Replicated(ObservationCursor cursor, TimeSpan behind, bool complete = true,
        long? polledAt = null)
    {
        var applied = new ObservationPosition(cursor.SessionId, cursor.HighWaterQ);
        return new(new ObservationReaderStatus(ObservationAvailability.Replicated, complete, null, cursor,
            cursor.HighWaterAt + behind, null, polledAt, applied), cursor.SessionId, cursor.HighWaterQ, applied);
    }

    private sealed class Harness
    {
        private readonly Guid _session = Guid.NewGuid();

        public Harness(bool multiReplica = true, TimeProvider? time = null)
        {
            Time = time ?? TimeProvider.System;
            ReplicationMode = Substitute.For<IObservationReplicationMode>();
            ReplicationMode.Enabled.Returns(multiReplica);
            Instances.ListByPluginInstanceAsync(Plugin, Arg.Any<CancellationToken>()).Returns(
                Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                    [WorkloadInstance.Create(Instance, Plugin, ModuleId, WorkloadId, DateTimeOffset.UnixEpoch)]));
            Locality(WorkloadSessionLocality.NoSession);
        }

        public TimeProvider Time { get; }
        public Guid Plugin { get; } = Guid.NewGuid();
        public Guid Instance { get; } = Guid.NewGuid();
        public Guid LastSession => _session;
        public IWorkloadInstanceRepository Instances { get; } = Substitute.For<IWorkloadInstanceRepository>();
        public IWorkloadSessionRegistry Sessions { get; } = Substitute.For<IWorkloadSessionRegistry>();
        public IObservationReaderViews Readers { get; } = Substitute.For<IObservationReaderViews>();
        public IObservationViewStore Store { get; } = Substitute.For<IObservationViewStore>();
        public IObservationReplicationMode ReplicationMode { get; }
        public ObservationLocalSessions LocalSessions { get; } = new(TimeProvider.System);

        public Func<Guid, bool> SingleCopy { get; set; } = _ => false;

        public void Locality(WorkloadSessionLocality locality) =>
            Sessions.GetLocalityAsync(Instance, Arg.Any<CancellationToken>()).Returns(locality);

        public void Reader(ObservationReaderView view, long? lastQ = null) =>
            Readers.Find(Instance).Returns(lastQ is { } q ? Behind(view, q, q) : view);

        public static ObservationReaderView Behind(ObservationReaderView view, long read, long applied) =>
            Stale(view, read, applied, applied);

        public static ObservationReaderView Stale(ObservationReaderView view, long read, long published, long live) =>
            view with
            {
                LastQ = read,
                LiveApplied = new ObservationPosition(view.CurrentSession, live),
                Status = view.Status with { Applied = new ObservationPosition(view.CurrentSession, published) },
            };

        public void CursorRead(ObservationCursor cursor, TimeSpan behind) =>
            Store.ReadCursorsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns(
                Task.FromResult(new ObservationCursorBatch(
                    new Dictionary<Guid, ObservationCursor?> { [Instance] = cursor }, cursor.HighWaterAt + behind)));

        public ObservationCursor Cursor(long hwQ, string paused = "") =>
            new(_session, 1, StreamId.Zero, StreamId.Zero, hwQ, hwQ, Now, false, null, null, string.Empty,
                string.Empty, null, paused, 0, "opt", 0);

        public WorkloadObservationView View() =>
            new(Plugin, Instances, new ObservationViewServices(ReplicationMode, Sessions, () => Readers, Store, LocalSessions,
                Time, NullLogger.Instance, SingleCopy));
    }
}
