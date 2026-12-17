using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using WorkloadInstanceRef = Reeve.PluginAbstractions.WorkloadInstanceRef;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationReaderServiceTests(RedisContainerFixture redis)
    : ObservationStoreTestBase(redis), IAsyncLifetime
{
    private const string ModuleId = "acme.test";
    private const string PluginVersion = "1.0";
    private const string WorkloadId = "wl-1";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid A = Guid.NewGuid();

    private readonly List<Guid> _extraInstances = [];
    private readonly IWorkloadSessionRegistry _sessions = Substitute.For<IWorkloadSessionRegistry>();

    [Fact]
    public async Task An_owners_observations_reach_the_consumer_of_a_replica_that_follows_the_instance()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await using var writer = await OpenWriterAsync(Instance, A);
        await h.StartAsync();

        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        writer.Assign("m2", Encoding.UTF8.GetBytes("{\"v\":2}"));

        await EventuallyAsync(() => h.Consumer.Observations.Count == 2, "both observations were delivered");

        h.Consumer.Observations.Select(o => o.Sequence).Should().Equal(1, 2);
        h.Consumer.Observations.Select(o => o.PayloadJson).Should().Equal("{\"v\":1}", "{\"v\":2}");
        h.Service.Find(Instance)!.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task Two_instances_are_both_served_although_the_budget_fits_only_one_a_round()
    {
        var second = NewInstance();
        await using var h = Build(Tuned(readerMaxReplyBytes: WorkloadObservationReplicationOptions.KiB));
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        await FillAsync(Instance, A);
        await FillAsync(second, Guid.NewGuid());

        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        h.Service.Find(Instance).Should().NotBeNull();
        h.Service.Find(second).Should().NotBeNull();

        await h.Service.PollRoundAsync(CancellationToken.None);

        var moved = new[] { Instance, second }.Count(id => h.Service.Find(id)!.Position != StreamId.Zero);
        moved.Should().Be(1, "an instance whose share does not fit the round waits for the next one");

        await h.Service.PollRoundAsync(CancellationToken.None);

        new[] { Instance, second }.Should().NotBeEmpty().And.OnlyContain(id => h.Service.Find(id)!.Position != StreamId.Zero);
    }

    [Fact]
    public async Task Every_instance_is_served_in_one_round_when_the_budget_has_room_for_them_all()
    {
        var second = NewInstance();
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        await FillAsync(Instance, A);
        await FillAsync(second, Guid.NewGuid());

        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);

        new[] { Instance, second }.Should().NotBeEmpty().And.OnlyContain(id => h.Service.Find(id)!.Position != StreamId.Zero);
    }

    [Fact]
    public async Task The_follow_set_drops_an_instance_whose_plugin_unloaded_and_picks_up_a_new_one()
    {
        var second = NewInstance();
        await using var h = Build();
        h.Follow(Instance, WorkloadId);

        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        h.Service.Find(Instance).Should().NotBeNull();
        h.Service.Find(second).Should().BeNull();

        h.Follow(second, "wl-2");
        h.Loaded = false;
        await h.RefreshAsync();

        h.Service.Find(Instance).Should().BeNull("a plugin that is no longer loaded here has nothing to observe with");
        h.Service.Find(second).Should().BeNull();
        h.Instances.Should().BeEmpty();

        h.Loaded = true;
        await h.RefreshAsync();

        h.Service.Find(Instance).Should().NotBeNull();
        h.Service.Find(second).Should().NotBeNull("a row that appeared is followed at the next refresh");

        h.Rows.Remove(Instance);
        await h.RefreshAsync();

        h.Service.Find(Instance).Should().BeNull("an instance whose row went is no longer followed");
        h.Service.Find(second).Should().NotBeNull();
    }

    [Fact]
    public async Task A_refresh_asked_for_now_follows_a_plugin_loaded_since_the_last_one()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        h.Loaded = false;
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Rounds > 0, "the loop ran the round it starts with");
        h.Service.Find(Instance).Should().BeNull("the plugin was not loaded when the loop refreshed");

        h.Loaded = true;
        await h.Service.RefreshNowAsync(CancellationToken.None).WaitAsync(Deadline);

        h.Service.Find(Instance).Should().NotBeNull("a refresh asked for now does not wait for the cached set to lapse");
    }

    [Fact]
    public async Task A_refresh_asked_for_while_one_is_listing_waits_for_one_that_lists_after_it()
    {
        var listing = new RoundGate();
        await using var h = Build();
        h.Rows.Listing = listing.Hold;
        listing.Arm();
        await h.StartAsync();
        await listing.Entered();

        h.Follow(Instance, WorkloadId);
        var refresh = h.Service.RefreshNowAsync(CancellationToken.None);
        listing.Release();
        await refresh.WaitAsync(Deadline);

        h.Service.Find(Instance).Should().NotBeNull("the refresh already listing read the rows before the instance had one");
    }

    [Fact]
    public async Task An_instance_whose_plugin_consumes_no_observations_is_never_followed()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        h.Consumes = false;

        await h.Service.RefreshIfDueAsync(CancellationToken.None);

        h.Service.Find(Instance).Should().BeNull();
        h.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task A_followed_instance_with_a_gap_hints_the_owner_once_inside_the_hint_interval()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, A, null, OptOf(), force: false);

        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);

        var hint = (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq");
        hint.Should().NotBeNull("a cold start with nothing to restore asks the owner for a checkpoint");

        await h.Service.PollRoundAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);

        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq")).Should().Be(hint);
    }

    [Fact]
    public async Task One_instance_that_cannot_be_read_never_stops_the_others()
    {
        var second = NewInstance();
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        await FillAsync(second, Guid.NewGuid());

        await Db.StringSetAsync(ObservationKeys.Stream(Instance), "not a stream");
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);

        h.Service.Find(second)!.Position.Should().NotBe(StreamId.Zero);
        h.Service.Find(Instance)!.Position.Should().Be(StreamId.Zero);
        h.Service.Find(Instance)!.Availability.Should().Be(ObservationAvailability.Unavailable);

        await Db.KeyDeleteAsync(ObservationKeys.Stream(Instance));
        await h.Service.PollRoundAsync(CancellationToken.None);

        h.Service.Find(second)!.Position.Should().NotBe(StreamId.Zero);
    }

    [Fact]
    public async Task The_loop_survives_a_store_that_cannot_reach_redis_and_resumes()
    {
        var outage = new Outage();
        await using var h = Build(store: await BrokenStoreAsync(outage));
        h.Follow(Instance, WorkloadId);
        await using var writer = await OpenWriterAsync(Instance, A);
        await h.StartAsync();

        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        await EventuallyAsync(() => h.Consumer.Observations.Count == 1, "the first observation was delivered");

        outage.Broken = true;
        var rounds = h.Service.Rounds;
        await EventuallyAsync(() => h.Service.Rounds > rounds + 1, "the loop kept running while Redis was gone");
        writer.Assign("m2", Encoding.UTF8.GetBytes("{\"v\":2}"));
        h.Consumer.Observations.Should().HaveCount(1, "nothing can be read while the store cannot reach Redis");

        outage.Broken = false;

        await EventuallyAsync(() => h.Consumer.Observations.Count == 2, "reading resumed where it stopped");
        h.Consumer.Observations.Select(o => o.Sequence).Should().Equal(1, 2);
    }

    [Fact]
    public async Task A_failed_round_is_a_round_the_loop_ran_but_never_one_that_succeeded()
    {
        var outage = new Outage();
        await using var h = Build(store: await BrokenStoreAsync(outage));
        h.Follow(Instance, WorkloadId);
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Find(Instance) is not null && h.Service.Rounds > 1, "the loop follows the instance");

        outage.Broken = true;
        var rounds = h.Service.Rounds;
        var failedRounds = h.Service.FailedRounds;
        await EventuallyAsync(() => h.Service.Rounds > rounds + 1, "a round failed after the outage began");
        var succeeded = h.Service.LastSuccessfulRoundAt;
        rounds = h.Service.Rounds;
        await EventuallyAsync(() => h.Service.Rounds > rounds + 2, "more rounds failed");

        h.Service.LastSuccessfulRoundAt.Should().Be(succeeded, "a round that could not reach Redis is not progress");
        h.Service.FailedRounds.Should().BeGreaterThan(failedRounds, "the outage's rounds counted as failed, not just as rounds run");

        outage.Broken = false;
        await EventuallyAsync(() => h.Service.LastSuccessfulRoundAt > succeeded, "a round succeeded again");

        var failedAfterRecovery = h.Service.FailedRounds;
        rounds = h.Service.Rounds;
        await EventuallyAsync(() => h.Service.Rounds > rounds + 1, "the loop kept running after recovery");
        h.Service.FailedRounds.Should().Be(failedAfterRecovery, "a round that reached Redis again is not counted as a failure");
    }

    [Fact]
    public async Task The_loop_refreshes_the_instance_count_the_budget_is_reported_on()
    {
        var counts = 0;
        var shares = new ObservationShareProvider(_ =>
            {
                Interlocked.Increment(ref counts);
                return Task.FromResult(7L);
            }, Options.Create(Tuned()), TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        await using var h = Build(shares: shares);
        shares.Report.Instances.Should().Be(1, "nothing has counted yet");

        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Rounds > 2, "the loop ran a few rounds");

        shares.Report.Instances.Should().Be(7, "a replica with no writer of its own still reports on the real count");
        Volatile.Read(ref counts).Should().Be(1, "the count is cached for InstanceCountCacheSeconds, not taken per round");
    }

    [Fact]
    public async Task A_requested_poll_runs_a_round_without_waiting_for_the_interval()
    {
        await using var h = Build(Tuned(pollIntervalMs: 10_000));
        h.Follow(Instance, WorkloadId);
        await using var writer = await OpenWriterAsync(Instance, A);
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Rounds > 0, "the loop ran its first round");

        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        await EventuallyAsync(async () => await Db.StreamLengthAsync(ObservationKeys.Stream(Instance)) > 1,
            "the owner appended the observation");
        var rounds = h.Service.Rounds;

        await h.Service.RefreshNowAsync(CancellationToken.None).WaitAsync(Deadline);

        h.Service.Rounds.Should().BeGreaterThan(rounds, "asking for a poll runs one instead of waiting out the interval");
        await EventuallyAsync(() => h.Consumer.Observations.Count == 1, "the requested poll delivered");
    }

    [Fact]
    public async Task A_requested_poll_waits_for_a_full_round_rather_than_the_dirty_round_it_found_running()
    {
        var gate = new RoundGate();
        await using var h = Build(Tuned(readerMode: ObservationReaderMode.Interrupt, idlePollMs: 60_000),
            store: await GatedStoreAsync(gate));
        h.Follow(Instance, WorkloadId);
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Rounds >= 1 && h.Service.Find(Instance) is not null,
            "the loop ran the full round it starts with");

        var requested = new RoundGate();
        h.Probe.Recorded = m =>
        {
            if (m.Name == ObservationMetrics.ReaderRoundsTotal && m.Tag("cause") == ObservationReaderSchedule.RequestedCause)
                requested.Hold();
        };
        requested.Arm();
        gate.Arm();
        await h.Bus.HintAsync(Instance);
        await gate.Entered();
        var poll = h.Service.RefreshNowAsync(CancellationToken.None);
        gate.Release();
        await requested.Entered();

        await FluentActions.Awaiting(() => poll.WaitAsync(TimeSpan.FromMilliseconds(500))).Should()
            .ThrowAsync<TimeoutException>("the dirty round that finished read only the hinted instance");
        requested.Release();
        await poll.WaitAsync(Deadline);
        h.Rounds("dirty").Should().Be(1, "the hint's round was running when the poll was asked for");
    }

    [Fact]
    public async Task Hints_during_a_backoff_do_not_put_off_retrying_the_full_round_that_failed()
    {
        await using var scene = await FailedFullRoundAsync();

        using var within = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!scene.SecondReplicated)
        {
            if (within.IsCancellationRequested)
                throw new TimeoutException("The un-hinted reader waited for the sixty-second full round.");
            await scene.Harness.Bus.HintAsync(Instance);
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task A_storm_of_hints_cannot_hold_off_the_retry_of_a_failed_full_round()
    {
        await using var scene = await FailedFullRoundAsync();

        using var storming = new CancellationTokenSource();
        var storm = Task.Run(async () =>
        {
            while (!storming.IsCancellationRequested)
            {
                await scene.Harness.Bus.HintAsync(Instance);
                await Task.Yield();
            }
        });
        try
        {
            using var within = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!scene.SecondReplicated)
            {
                if (within.IsCancellationRequested)
                    throw new TimeoutException("A storm of hints held off the one-second retry, which should come long " +
                                               "before the minute-long idle round.");
                await Task.Delay(20);
            }
        }
        finally
        {
            await storming.CancelAsync();
            await storm;
        }
    }

    [Fact]
    public async Task A_polling_reader_never_listens_for_hints()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await h.StartAsync();

        await EventuallyAsync(() => h.Service.Rounds > 2, "the loop is polling");

        h.Bus.Subscribed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_interrupt_reader_listens_while_it_runs_and_stops_listening_when_it_stops()
    {
        var h = Build(Tuned(readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000));
        await using (h)
        {
            await h.StartAsync();
            await EventuallyAsync(() => h.Bus.Listening, "the loop subscribed");
            h.Bus.Subscribed.Should().Equal(ClusterChannels.ObservationAppended);
        }

        h.Bus.Listening.Should().BeFalse("a stopped loop wants no more hints");
    }

    [Fact]
    public async Task An_interrupt_reader_reads_a_hinted_instance_without_waiting_for_its_full_round()
    {
        await using var h = Build(Tuned(readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000));
        h.Follow(Instance, WorkloadId);
        await using var writer = await OpenWriterAsync(Instance, A);
        await h.StartAsync();
        await EventuallyAsync(() => h.Rounds("full") >= 1, "the loop ran the full round it starts with");
        var fullRounds = h.Rounds("full");

        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        await EventuallyAsync(async () => await Db.StreamLengthAsync(ObservationKeys.Stream(Instance)) > 1,
            "the owner appended the observation");
        await h.Bus.HintAsync(Instance);

        await EventuallyAsync(() => h.Consumer.Observations.Count == 1 && h.Rounds("dirty") >= 1,
            "the hinted instance was read");
        h.Rounds("dirty").Should().Be(1, "one hint, one read of the instance it named");
        h.Rounds("full").Should().Be(fullRounds, "nothing waited for the thirty-second full round");
    }

    [Fact]
    public async Task A_hint_reads_the_instance_it_names_and_no_other()
    {
        var second = NewInstance();
        await using var h = Build(Tuned(readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000));
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        await using var writer = await OpenWriterAsync(Instance, A);
        await using var other = await OpenWriterAsync(second, Guid.NewGuid());
        await h.StartAsync();
        await EventuallyAsync(() => h.Rounds("full") >= 1 && new[] { Instance, second }.All(id =>
            h.Service.Find(id)?.Position is { } at && at != StreamId.Zero), "the first full round read both open markers");
        var fullRounds = h.Rounds("full");
        var secondAt = h.Service.Find(second)!.Position;

        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        other.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":2}"));
        await EventuallyAsync(async () => await Db.StreamLengthAsync(ObservationKeys.Stream(Instance)) > 1
                                          && await Db.StreamLengthAsync(ObservationKeys.Stream(second)) > 1,
            "both owners appended");
        await h.Bus.HintAsync(Instance);

        await EventuallyAsync(() => h.Consumer.Observations.Count >= 1 && h.Rounds("dirty") >= 1,
            "the hinted instance was read");
        h.Consumer.Observations.Select(o => o.Instance.InstanceId).Should().Equal(Instance);
        h.Service.Find(second)!.Position.Should().Be(secondAt, "nothing hinted the second instance");
        h.Rounds("full").Should().Be(fullRounds, "the thirty-second full round never ran");
    }

    [Fact]
    public async Task An_adaptive_reader_goes_busy_once_a_hinted_round_delivers()
    {
        await using var h = Build(Tuned(readerMode: ObservationReaderMode.Adaptive, idlePollMs: 30_000));
        h.Follow(Instance, WorkloadId);
        await using var writer = await OpenWriterAsync(Instance, A);
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Rounds >= 1 && h.ModeState() == "idle", "the loop waits on hints");
        var busyRounds = h.RoundsCaused(ObservationReaderSchedule.BusyCause);

        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        await EventuallyAsync(async () => await Db.StreamLengthAsync(ObservationKeys.Stream(Instance)) > 1,
            "the owner appended the observation");
        await h.Bus.HintAsync(Instance);

        await EventuallyAsync(() => h.RoundsCaused(ObservationReaderSchedule.BusyCause) > busyRounds,
            "a delivery made the loop poll everything on the short interval");
    }

    [Fact]
    public async Task A_bus_reconnect_runs_a_full_round_at_once()
    {
        await using var h = Build(Tuned(readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000));
        h.Follow(Instance, WorkloadId);
        await h.StartAsync();
        await EventuallyAsync(() => h.Rounds("full") >= 1, "the loop ran the full round it starts with");

        await h.Bus.ReconnectAsync();

        await EventuallyAsync(() => h.RoundsCaused(ObservationReaderSchedule.RequestedCause) >= 1,
            "hints lost while the subscription was down are made up for by a full round");
    }

    [Fact]
    public async Task A_poll_asked_for_one_instance_reads_that_instance_and_no_other()
    {
        var second = NewInstance();
        await using var h = Build(Tuned(pollIntervalMs: 10_000));
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        await FillAsync(Instance, A);
        await FillAsync(second, Guid.NewGuid());
        await h.Service.RefreshIfDueAsync(CancellationToken.None);

        await h.Service.PollNowAsync(second, CancellationToken.None).WaitAsync(Deadline);

        h.Service.Find(second)!.Position.Should().NotBe(StreamId.Zero, "the instance the nudge named was read");
        h.Service.Find(Instance)!.Position.Should().Be(StreamId.Zero, "a nudge for one instance costs the others nothing");
        h.Service.Rounds.Should().Be(0, "a targeted poll is not a round over the whole follow set");
    }

    [Fact]
    public async Task Presence_is_read_once_for_the_whole_follow_set_rather_than_once_per_instance()
    {
        var second = NewInstance();
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        await FillAsync(Instance, A);
        await FillAsync(second, Guid.NewGuid());
        await h.Service.RefreshIfDueAsync(CancellationToken.None);

        await h.Service.PollRoundAsync(CancellationToken.None);

        h.Instances.Should().HaveCount(2, "both instances were served this round");
        await _sessions.Received(1).GetAllAsync(Arg.Any<CancellationToken>());
        await _sessions.DidNotReceiveWithAnyArgs().GetSessionAsync(default, default);
    }

    [Fact]
    public async Task A_poll_asked_for_an_instance_this_replica_does_not_follow_reads_nothing()
    {
        await using var h = Build(Tuned(pollIntervalMs: 10_000));
        h.Follow(Instance, WorkloadId);
        await FillAsync(Instance, A);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);

        await h.Service.PollNowAsync(NewInstance(), CancellationToken.None).WaitAsync(Deadline);

        h.Service.Find(Instance)!.Position.Should().Be(StreamId.Zero);
    }

    [Fact]
    public async Task The_loop_keeps_the_liveness_key_alive_whether_or_not_this_replica_sweeps()
    {
        await Db.StringSetAsync(ObservationKeys.Alive, "1", TimeSpan.FromSeconds(20));
        try
        {
            await using var h = Build();
            await h.StartAsync();

            await EventuallyAsync(async () => await Db.KeyTimeToLiveAsync(ObservationKeys.Alive) > TimeSpan.FromSeconds(60),
                "the reader loop extended the key a leader move would otherwise let expire");
        }
        finally
        {
            await Db.KeyDeleteAsync(ObservationKeys.Alive);
        }
    }

    [Fact]
    public async Task The_loop_never_recreates_a_missing_liveness_key()
    {
        await Db.KeyDeleteAsync(ObservationKeys.Alive);
        await using var h = Build();

        await h.Service.KeepAliveIfDueAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Alive)).Should().BeFalse("only the sweep ends a gap, and it taints first");
    }

    [Fact]
    public async Task A_single_replica_runs_no_reader_and_touches_no_observation_key()
    {
        await using var h = Build(Tuned(enabled: false), multiReplica: false);
        h.Follow(Instance, WorkloadId);

        await h.StartAsync();
        await Task.Delay(300);

        h.Service.Rounds.Should().Be(0);
        h.Service.Find(Instance).Should().BeNull();
        h.Rows.Listed.Should().Be(0, "the follow set is never computed");
        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse();
    }

    [Fact]
    public async Task A_disabled_feature_runs_no_reader_and_touches_no_observation_key()
    {
        await using var h = Build(Tuned(enabled: false));
        h.Follow(Instance, WorkloadId);

        await h.StartAsync();
        await Task.Delay(300);

        h.Service.Rounds.Should().Be(0);
        h.Service.Find(Instance).Should().BeNull();
        h.Rows.Listed.Should().Be(0);
        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_reloaded_under_the_same_instance_is_followed_by_a_reader_of_its_own()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await FillAsync(Instance, A);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        var first = h.Service.Find(Instance);
        first.Should().NotBeNull();

        var reloaded = h.Reload();
        await h.RefreshAsync();

        h.Service.Find(Instance).Should().NotBeSameAs(first);
        await EventuallyAsync(async () =>
        {
            await h.Service.PollRoundAsync(CancellationToken.None);
            return reloaded.Observations.Count == 1;
        }, "the reader of the reloaded plugin delivered");
        h.Consumer.Observations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_that_replicates_something_else_after_a_refresh_is_followed_by_a_reader_of_its_own()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        var first = h.Service.Find(Instance);

        h.Version = "2.0";
        await h.RefreshAsync();

        h.Service.Find(Instance).Should().NotBeSameAs(first, "the opt a reader matches the owner against has changed");
    }

    [Fact]
    public async Task A_reply_that_filled_its_count_makes_the_next_round_follow_at_once()
    {
        await using var h = Build(Tuned(readerMaxReplyBytes: 2 * WorkloadObservationReplicationOptions.KiB));
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, A, null, OptOf(), force: false);
        for (var q = 1; q <= 20; q++)
            await Store.AppendAsync(Instance, A, [Data(q)], assignedQ: q, shareBytes: 8 * MiB);

        await h.Service.RefreshIfDueAsync(CancellationToken.None);

        (await h.Service.PollRoundAsync(CancellationToken.None)).Should().BeTrue();

        var rounds = 0;
        while (await h.Service.PollRoundAsync(CancellationToken.None) && rounds++ < 50) { }

        rounds.Should().BeLessThan(50, "the stream is read out in the end");
        await EventuallyAsync(() => h.Consumer.Observations.Count == 20, "every entry reached the plugin");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_single_replica_answers_a_requested_poll_according_to_the_setting(
        bool enabled)
    {
        await using var h = Build(Tuned(enabled: enabled), multiReplica: false);
        h.Follow(Instance, WorkloadId);
        await h.StartAsync();

        await h.Service.RefreshNowAsync(CancellationToken.None).WaitAsync(Deadline);

        if (enabled)
            h.Service.Rounds.Should().BeGreaterThan(0, "explicit opt-in runs replication on a single node");
        else
            h.Service.Rounds.Should().Be(0, "a single node with replication disabled has no reader loop");
    }

    [Fact]
    public async Task A_clustered_host_with_replication_disabled_answers_a_requested_poll_without_reading()
    {
        await using var h = Build(Tuned(enabled: false));
        h.Follow(Instance, WorkloadId);
        await h.StartAsync();

        await h.Service.RefreshNowAsync(CancellationToken.None).WaitAsync(Deadline);

        h.Service.Rounds.Should().Be(0, "clustered session markers do not enable stream reading");
    }

    [Fact]
    public async Task A_round_that_could_not_be_read_leaves_no_reader_calling_itself_replicated()
    {
        var outage = new Outage();
        await using var h = Build(store: await BrokenStoreAsync(outage));
        h.Follow(Instance, WorkloadId);
        await FillAsync(Instance, A);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);
        h.Service.Find(Instance)!.Availability.Should().Be(ObservationAvailability.Replicated);

        outage.Broken = true;
        await Assert.ThrowsAnyAsync<Exception>(() => h.Service.PollRoundAsync(CancellationToken.None));

        h.Service.Find(Instance)!.Availability.Should().Be(ObservationAvailability.Unavailable);

        outage.Broken = false;
        await h.Service.PollRoundAsync(CancellationToken.None);

        h.Service.Find(Instance)!.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_refresh_never_waits_for_a_plugin_call_that_does_not_come_back()
    {
        await using var h = Build(Tuned(drainTimeoutSeconds: 120), blockingConsumer: true);
        h.Follow(Instance, WorkloadId);
        await FillAsync(Instance, A);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);
        await EventuallyAsync(() => h.Consumer.Blocking.IsCompleted, "the plugin is inside a call it never returns from");

        h.Rows.Remove(Instance);
        await h.RefreshAsync().WaitAsync(Deadline);

        h.Service.Find(Instance).Should().BeNull("the reader left the set although its plugin still holds a call");
        h.Consumer.Release();
    }

    public new async ValueTask DisposeAsync()
    {
        foreach (var instanceId in _extraInstances)
        {
            await Db.KeyDeleteAsync(ObservationKeys.All(instanceId));
            await Db.SetRemoveAsync(ObservationKeys.Instances, instanceId.ToString("N"));
        }

        await base.DisposeAsync();
    }

    private Guid NewInstance()
    {
        var instanceId = Guid.NewGuid();
        _extraInstances.Add(instanceId);
        return instanceId;
    }

    private async Task FillAsync(Guid instanceId, Guid sessionId)
    {
        await Store.OpenAsync(instanceId, sessionId, null, OptOf(), force: false);
        await Store.AppendAsync(instanceId, sessionId, [Data(1, payloadBytes: 600)], assignedQ: 1, shareBytes: 8 * MiB);
    }

    private async Task<RedisObservationStore> BrokenStoreAsync(Outage outage)
    {
        var real = await OtherConnectionAsync();
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_ =>
            outage.Broken ? throw new InvalidOperationException("the store cannot reach Redis") : real.GetDatabase());
        return new RedisObservationStore(multiplexer, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);
    }

    private async Task<BackoffScene> FailedFullRoundAsync()
    {
        var outage = new Outage();
        var second = NewInstance();
        var h = Build(Tuned(pollIntervalMs: 1_000, readerMode: ObservationReaderMode.Interrupt, idlePollMs: 60_000),
            store: await BrokenStoreAsync(outage));
        h.Follow(Instance, WorkloadId);
        h.Follow(second, "wl-2");
        var scene = new BackoffScene(h, second, await OpenWriterAsync(Instance, A),
            await OpenWriterAsync(second, Guid.NewGuid()));
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Rounds >= 1 && new[] { Instance, second }.All(id =>
            h.Service.Find(id)?.Availability == ObservationAvailability.Replicated), "both readers are replicated");

        outage.Broken = true;
        await h.Service.RefreshNowAsync(CancellationToken.None).WaitAsync(Deadline);
        h.Service.Find(second)!.Availability.Should().Be(ObservationAvailability.Unavailable, "its full round failed");
        outage.Broken = false;
        return scene;
    }

    private async Task<RedisObservationStore> GatedStoreAsync(RoundGate gate)
    {
        var real = await OtherConnectionAsync();
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_ =>
        {
            gate.Hold();
            return real.GetDatabase();
        });
        return new RedisObservationStore(multiplexer, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);
    }

    private async Task<WriterHandle> OpenWriterAsync(Guid instanceId, Guid sessionId)
    {
        var options = Tuned();
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), Options.Create(options),
            TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        var writer = new ObservationSessionWriter(instanceId, ObservationTestTelemetry.Workload, sessionId, OptIn(), Store, shares,
            new ObservationWriteQueue(options.WriterQueueBytes, new ObservationProcessBudget(options.WriterQueueProcessBytes)),
            options, _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System,
            TimeProvider.System.GetTimestamp(), null, NoObservationAppendHints.Instance, ObservationTestTelemetry.Metrics(), NullLogger.Instance);
        var handle = new WriterHandle(writer);
        await writer.WaitForStateAsync(ObservationWriterState.Open, CancellationToken.None).WaitAsync(Deadline);
        return handle;
    }

    private Harness Build(WorkloadObservationReplicationOptions? options = null, bool multiReplica = true,
        RedisObservationStore? store = null, bool blockingConsumer = false, ObservationShareProvider? shares = null)
    {
        options ??= Tuned();
        var rows = new Rows();
        var services = new ServiceCollection();
        services.AddScoped(_ => rows.Repository);
        var provider = services.BuildServiceProvider();

        var consumer = new RecordingConsumer { Blocks = blockingConsumer };
        var router = new FakeRouter(consumer);
        var targets = new FakeTargets();
        var mode = ObservationReplicationTestMode.Create(options.Enabled ?? multiReplica, clustered: multiReplica);
        var optIns = new ObservationOptInResolver(mode, targets, router,
            NullLogger<ObservationOptInResolver>.Instance);

        var followSet = new ObservationFollowSet(provider.GetRequiredService<IServiceScopeFactory>(), router, optIns,
            store ?? Store, new ObservationLocalSessions(TimeProvider.System),
            new ObservationDispatchGate(Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance),
            _sessions, Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLoggerFactory.Instance);
        shares ??= new ObservationShareProvider(_ => Task.FromResult(1L), Options.Create(options),
            TimeProvider.System, ObservationTestTelemetry.Metrics(),
            NullLogger<ObservationShareProvider>.Instance);
        var bus = new HintBus();
        var probe = new ObservationMeterProbe();
        var service = new ObservationReaderService(mode, followSet, store ?? Store, shares, bus, Options.Create(options),
            TimeProvider.System, probe.Metrics, NullLogger<ObservationReaderService>.Instance);
        return new Harness(service, followSet, provider, rows, router, targets, consumer, bus, probe);
    }

    private static WorkloadObservationReplicationOptions Tuned(bool enabled = true, int pollIntervalMs = 50,
        long readerMaxReplyBytes = WorkloadObservationReplicationOptions.MiB, int? drainTimeoutSeconds = null,
        ObservationReaderMode readerMode = ObservationReaderMode.Polling, int idlePollMs = 5_000) => new()
    {
        Enabled = enabled,
        HandoverDrainTimeoutSeconds = drainTimeoutSeconds,
        PollIntervalMilliseconds = pollIntervalMs,
        ReaderMaxReplyBytes = readerMaxReplyBytes,
        TotalBudgetBytes = 64 * MiB,
        PerStreamBudgetBytes = 64 * MiB,
        BatchIntervalMilliseconds = 5,
        HeartbeatIntervalMilliseconds = 100,
        OpenRetryMilliseconds = 20,
        HandoverGraceMilliseconds = 300,
        InstanceCountCacheSeconds = 3600,
        ReaderMode = readerMode,
        IdlePollIntervalMilliseconds = idlePollMs,
    };

    private static ObservationOptIn OptIn() =>
        ObservationOptIn.From(new HashSet<string> { "k" }, ObservedTelemetry.None, ModuleId, PluginVersion);

    private static string OptOf() => OptIn().Opt;

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(20);
        }
    }

    private static Task EventuallyAsync(Func<bool> condition, string what) =>
        EventuallyAsync(() => Task.FromResult(condition()), what);

    private sealed class Outage
    {
        public volatile bool Broken;
    }

    private sealed class BackoffScene(Harness harness, Guid second, WriterHandle first, WriterHandle other)
        : IAsyncDisposable
    {
        public Harness Harness => harness;

        public bool SecondReplicated =>
            harness.Service.Find(second)?.Availability == ObservationAvailability.Replicated;

        public async ValueTask DisposeAsync()
        {
            await first.DisposeAsync();
            await other.DisposeAsync();
            await harness.DisposeAsync();
        }
    }

    private sealed class RoundGate
    {
        private readonly SemaphoreSlim _entered = new(0);
        private readonly ManualResetEventSlim _released = new(false);
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public void Hold()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            _entered.Release();
            _released.Wait(Deadline);
        }

        public async Task Entered()
        {
            if (!await _entered.WaitAsync(Deadline)) throw new TimeoutException("Nothing reached the gate.");
        }

        public void Release() => _released.Set();
    }

    private sealed class Harness(
        ObservationReaderService service,
        ObservationFollowSet followSet,
        ServiceProvider provider,
        Rows rows,
        FakeRouter router,
        FakeTargets targets,
        RecordingConsumer consumer,
        HintBus bus,
        ObservationMeterProbe probe) : IAsyncDisposable
    {
        private bool _started;

        public ObservationReaderService Service => service;
        public HintBus Bus => bus;
        public ObservationMeterProbe Probe => probe;

        public double Rounds(string kind) =>
            probe.Seen(ObservationMetrics.ReaderRoundsTotal).Where(m => m.Tag("kind") == kind).Sum(m => m.Value);

        public double RoundsCaused(string cause) =>
            probe.Seen(ObservationMetrics.ReaderRoundsTotal).Where(m => m.Tag("cause") == cause).Sum(m => m.Value);

        public string ModeState()
        {
            probe.Collect();
            return probe.Seen(ObservationMetrics.ReaderModeGauge) is [.., var last] ? last.Tag("state") : string.Empty;
        }
        public Rows Rows => rows;
        public RecordingConsumer Consumer => consumer;
        public IReadOnlyList<Guid> Instances => followSet.Instances;

        public bool Loaded
        {
            get => router.Loaded;
            set => router.Loaded = value;
        }

        public bool Consumes
        {
            get => router.Consumes;
            set => router.Consumes = value;
        }

        public string Version
        {
            get => router.Version;
            set => router.Version = value;
        }

        public RecordingConsumer Reload()
        {
            var reloaded = new RecordingConsumer();
            router.Consumer = reloaded;
            return reloaded;
        }

        public void Follow(Guid instanceId, string workloadId)
        {
            rows.Add(instanceId, workloadId);
            targets.Map[instanceId] = workloadId;
        }

        public async Task StartAsync()
        {
            _started = true;
            await service.StartAsync(CancellationToken.None);
        }

        public Task RefreshAsync() => followSet.RefreshAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            if (_started) await service.StopAsync(CancellationToken.None);
            service.Dispose();
            await followSet.DisposeAsync();
            await provider.DisposeAsync();
            probe.Dispose();
        }
    }

    private sealed class WriterHandle : IAsyncDisposable
    {
        private readonly ObservationSessionWriter _writer;
        private readonly CancellationTokenSource _stopping = new();
        private long _received = 1_726_531_200_000;

        public WriterHandle(ObservationSessionWriter writer)
        {
            _writer = writer;
            _ = writer.RunAsync(_stopping.Token);
        }

        public void Assign(string messageId, byte[] payload) =>
            _writer.Completed(_writer.Assign("k", messageId, Interlocked.Increment(ref _received), payload));

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _writer.DisposeAsync();
            _stopping.Dispose();
        }
    }

    private sealed class Rows
    {
        private readonly List<WorkloadInstance> _rows = [];
        private int _listed;

        public Rows()
        {
            Repository = Substitute.For<IWorkloadInstanceRepository>();
            Repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref _listed);
                IReadOnlyList<WorkloadInstance> listed;
                lock (_rows) listed = [.. _rows];
                Listing?.Invoke();
                return Task.FromResult(listed);
            });
        }

        public IWorkloadInstanceRepository Repository { get; }

        public Action? Listing { get; set; }

        public int Listed => Volatile.Read(ref _listed);

        public void Add(Guid instanceId, string workloadId)
        {
            lock (_rows) _rows.Add(WorkloadInstance.Create(instanceId, Owner, ModuleId, workloadId, DateTimeOffset.UnixEpoch));
        }

        public void Remove(Guid instanceId)
        {
            lock (_rows) _rows.RemoveAll(row => row.Id == instanceId);
        }
    }

    private sealed class FakeTargets : IWorkloadDeviceIngestionResolver
    {
        public long LifecycleGenerationOf(Guid moduleInstanceId) => 0;

        private readonly IDeviceEventSink _sink = Substitute.For<IDeviceEventSink>();

        public Dictionary<Guid, string> Map { get; } = [];

        public ValueTask<IDeviceEventSink?> ResolveAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default) =>
            new(Map.ContainsKey(workloadInstanceId) ? _sink : null);

        public ValueTask<WorkloadIngestionTarget?> ResolveTargetAsync(Guid workloadInstanceId,
            CancellationToken cancellationToken = default) =>
            new(Map.TryGetValue(workloadInstanceId, out var workloadId)
                ? new WorkloadIngestionTarget(_sink, Owner, ModuleId, workloadId)
                : null);
    }

    private sealed class FakeRouter(IAdapterObservationConsumer consumer) : IPluginDataFrameRouter
    {
        private readonly IAdapterObservationCheckpointSource _checkpoints = new NoCheckpoints();
        private volatile IAdapterObservationConsumer _consumer = consumer;
        private long _incarnation = 1;
        public volatile bool Loaded = true;
        public volatile bool Consumes = true;
        public volatile string Version = PluginVersion;

        public IAdapterObservationConsumer Consumer
        {
            get => _consumer;
            set
            {
                _consumer = value;
                Interlocked.Increment(ref _incarnation);
            }
        }

        public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

        public bool IsInstanceLoaded(Guid pluginInstanceId) => Loaded;

        public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;

        public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId) =>
            Loaded && Consumes ? _consumer : null;

        public Reeve.Infrastructure.Plugins.PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) =>
            Loaded && Consumes
                ? new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(_consumer, _checkpoints), Interlocked.Read(ref _incarnation))
                : null;

        public string? GetPluginVersion(Guid pluginInstanceId) => Version;
    }

    private sealed class NoCheckpoints : IAdapterObservationCheckpointSource
    {
        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            ValueTask.FromResult<AdapterObservationCheckpoint?>(null);

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            ValueTask.CompletedTask;
    }

    private sealed class RecordingConsumer : IAdapterObservationConsumer
    {
        private readonly ConcurrentQueue<AdapterObservation> _observations = new();
        private readonly ConcurrentQueue<AdapterObservationGap> _gaps = new();
        private readonly SemaphoreSlim _held = new(0);
        private readonly TaskCompletionSource _blocking = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Blocks { get; init; }

        public Task Blocking => _blocking.Task;

        public void Release() => _held.Release();

        public IReadOnlyList<AdapterObservation> Observations => _observations.ToList();
        public IReadOnlyList<AdapterObservationGap> Gaps => _gaps.ToList();

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "k" };
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public async ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            if (Blocks)
            {
                _blocking.TrySetResult();
                await _held.WaitAsync(CancellationToken.None);
            }

            _observations.Enqueue(observation);
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
        {
            _gaps.Enqueue(gap);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HintBus : IClusterBus
    {
        private readonly Lock _lock = new();
        private readonly List<string> _subscribed = [];
        private Func<ObservationAppendedHint, CancellationToken, Task>? _handler;
        private Func<CancellationToken, Task>? _reconcile;

        public IReadOnlyList<string> Subscribed
        {
            get { lock (_lock) return [.. _subscribed]; }
        }

        public bool Listening
        {
            get { lock (_lock) return _handler is not null; }
        }

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            Task.FromResult(0L);

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler,
            Func<CancellationToken, Task>? onReconcile = null)
        {
            lock (_lock)
            {
                _subscribed.Add(channel);
                _handler = (hint, ct) => handler((T)(object)hint, ct);
                _reconcile = onReconcile;
            }

            return new Unsubscription(this);
        }

        public Task HintAsync(Guid instanceId)
        {
            Func<ObservationAppendedHint, CancellationToken, Task>? handler;
            lock (_lock) handler = _handler;
            return handler?.Invoke(new ObservationAppendedHint(instanceId), CancellationToken.None) ?? Task.CompletedTask;
        }

        public Task ReconnectAsync()
        {
            Func<CancellationToken, Task>? reconcile;
            lock (_lock) reconcile = _reconcile;
            return reconcile?.Invoke(CancellationToken.None) ?? Task.CompletedTask;
        }

        private sealed class Unsubscription(HintBus bus) : IDisposable
        {
            public void Dispose()
            {
                lock (bus._lock)
                {
                    bus._handler = null;
                    bus._reconcile = null;
                }
            }
        }
    }
}
