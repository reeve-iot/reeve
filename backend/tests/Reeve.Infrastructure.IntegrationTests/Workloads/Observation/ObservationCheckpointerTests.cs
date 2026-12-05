using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationCheckpointerTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis), IAsyncLifetime
{
    private const string WorkloadId = "wl-1";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly ObservationOptIn Replicating =
        ObservationOptIn.From(new HashSet<string> { "k" }, ObservedTelemetry.None, "acme/adapter", "1.0.0");

    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-09-17T10:00:00Z"));
    private readonly CapturingLogger _logger = new();
    private readonly ObservationLocalSessions _localSessions = new(TimeProvider.System);
    private readonly ObservationMeterProbe _probe = new();
    private ObservationDispatchGate _gate = null!;
    private (long Q, StreamId? ResumeId) _position;
    private long _pluginIncarnation;

    public new async ValueTask DisposeAsync()
    {
        _probe.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_published_checkpoint_records_its_bytes_and_a_reader_that_takes_it_records_its_age()
    {
        const string json = "{\"state\":\"ümlaut\"}";
        var plugin = new FakePlugin { Json = json, Complete = true };
        await using var writer = await OpenWriterAsync(A);
        writer.AssignAndComplete("m1");
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.LastQ == 1, "one observation appended");

        await Checkpointer(plugin, A, writer.Writer.CheckpointPosition).CheckpointNowAsync(CancellationToken.None);

        var written = _probe.Seen(ObservationMetrics.CheckpointBytes).Should().ContainSingle().Subject;
        written.Tag("workload").Should().Be(WorkloadId);
        written.Value.Should().Be(Encoding.UTF8.GetByteCount(json));

        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer, new FakePlugin());
        await PumpAsync(reader, () => _probe.Seen(ObservationMetrics.CheckpointAgeSeconds).Count > 0);

        var age = _probe.Seen(ObservationMetrics.CheckpointAgeSeconds)[0];
        age.Tag("workload").Should().Be(WorkloadId);
        age.Value.Should().BeGreaterThanOrEqualTo(0);
        _probe.TagValues().Should().NotBeEmpty().And.OnlyContain(value => !IsInstanceId(value));
    }

    [Fact]
    public async Task A_checkpoint_a_reader_resumes_from_loses_nothing_the_owner_appended()
    {
        var plugin = new FakePlugin { Json = "{\"state\":42}", Complete = true };
        await using var writer = await OpenWriterAsync(A);
        writer.AssignAndComplete("m1");
        writer.AssignAndComplete("m2");
        writer.AssignAndComplete("m3");
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.LastQ == 3, "three observations appended");
        var checkpointer = Checkpointer(plugin, A, writer.Writer.CheckpointPosition);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        var record = await Store.ReadCheckpointAsync(Instance);
        record.Should().NotBeNull();
        record!.SessionId.Should().Be(A);
        record.Q.Should().BeInRange(1, 3, "the recorded q is the completed one, never above it");
        record.Complete.Should().BeTrue();
        record.Json.Should().Be("{\"state\":42}");

        writer.AssignAndComplete("m4");
        writer.AssignAndComplete("m5");
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.LastQ == 5, "two more observations appended");

        var consumer = new RecordingConsumer();
        var restoring = new FakePlugin();
        await using var reader = Reader(consumer, restoring);
        await PumpAsync(reader, () => consumer.Observations.Count == 5 - (int)record.Q);

        restoring.Restores.Should().Equal("{\"state\":42}");
        consumer.Observations.Select(o => o.Sequence).Should().Equal(Enumerable.Range((int)record.Q + 1, 5 - (int)record.Q)
            .Select(q => (long)q));
        consumer.Gaps.Should().BeEmpty();
        reader.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task No_checkpoint_is_published_while_the_completed_q_has_not_advanced()
    {
        var plugin = new FakePlugin();
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);

        _position = (0, null);
        _time.Advance(TimeSpan.FromMinutes(5));
        await checkpointer.TickAsync(CancellationToken.None);

        plugin.Created.Should().Be(0, "an owner whose sink returned nothing new has nothing to record");
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();

        _position = (7, null);
        await checkpointer.TickAsync(CancellationToken.None);

        plugin.Created.Should().Be(1);
        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(7);
    }

    [Fact]
    public async Task A_hint_publishes_a_checkpoint_and_is_not_honoured_twice_inside_its_interval()
    {
        var plugin = new FakePlugin();
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A, checkpointIntervalSeconds: 3600);
        _position = (1, null);

        await HintAsync();
        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(1, "a hint the owner has not answered yet publishes one");

        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(1, "the same hint is answered once");

        _time.Advance(TimeSpan.FromSeconds(11));
        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(1, "a hint that was never renewed is still the one already answered");

        await HintAsync();
        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(2, "a renewed hint past the interval is answered");

        await HintAsync();
        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(2, "another hint inside the interval waits");

        _time.Advance(TimeSpan.FromSeconds(11));
        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(3, "past the interval it is answered too");
    }

    [Fact]
    public async Task A_superseded_owner_never_lowers_its_successors_checkpoint()
    {
        var plugin = new FakePlugin();
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        var second = await Store.OpenAsync(Instance, B, null, Replicating.Opt, force: false);
        (await Store.CheckpointAsync(Instance, B, q: 9, second.OpenId, complete: true, "{\"state\":\"b\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);

        var superseded = Checkpointer(plugin, A);
        _position = (2, null);
        _time.Advance(TimeSpan.FromMinutes(5));
        await superseded.TickAsync(CancellationToken.None);
        await superseded.CheckpointNowAsync(CancellationToken.None);

        plugin.Created.Should().Be(0, "the cursor says this session is no longer the owner, so the plugin is never troubled");
        var record = await Store.ReadCheckpointAsync(Instance);
        record!.SessionId.Should().Be(B);
        record.Q.Should().Be(9);
    }

    [Fact]
    public async Task A_plugin_that_publishes_nothing_writes_no_checkpoint()
    {
        var plugin = new FakePlugin { Json = null };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);
        _position = (3, null);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        plugin.Created.Should().Be(1);
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
        checkpointer.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task An_oversize_checkpoint_is_refused_and_warned_about_once()
    {
        var plugin = new FakePlugin { Json = new string('x', 4096) };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A, perStreamBudgetBytes: WorkloadObservationReplicationOptions.KiB);
        _position = (3, null);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
        checkpointer.Accepted.Should().Be(0);
        _logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1, "a plugin that publishes too much is said so once");
    }

    [Fact]
    public async Task The_completed_q_is_read_before_the_plugin_is_asked()
    {
        var plugin = new FakePlugin();
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);
        _position = (4, null);
        plugin.OnCreate = () => _position = (99, null);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(4);
    }

    [Fact]
    public async Task A_checkpoint_whose_session_ends_while_the_plugin_answers_is_dropped_without_throwing()
    {
        using var ending = new CancellationTokenSource();
        var plugin = new FakePlugin { Complete = true, OnCreate = ending.Cancel };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);
        _position = (1, null);

        await checkpointer.Invoking(c => c.CheckpointNowAsync(ending.Token)).Should().NotThrowAsync();

        plugin.Created.Should().Be(1);
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull("a session that ended publishes nothing more");
    }

    [Fact]
    public async Task The_plugin_is_asked_under_the_instances_dispatch_gate()
    {
        var plugin = new FakePlugin();
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);
        _position = (1, null);

        var holder = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var publishing = Task.Run(() => checkpointer.CheckpointNowAsync(CancellationToken.None));
        await Task.Delay(200);
        plugin.Created.Should().Be(0, "an ingestor inside the plugin must never meet a checkpoint being made");

        holder.Dispose();
        await publishing.WaitAsync(Deadline);

        plugin.Created.Should().Be(1);
        (await Store.ReadCheckpointAsync(Instance)).Should().NotBeNull();
    }

    [Fact]
    public async Task An_owner_the_handover_could_not_prove_whole_never_publishes_a_complete_checkpoint()
    {
        var plugin = new FakePlugin { Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);
        _position = (1, null);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeTrue();

        checkpointer.MarkOwnerIncomplete();
        _position = (2, null);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        checkpointer.OwnerIncomplete.Should().BeTrue();
        var record = await Store.ReadCheckpointAsync(Instance);
        record!.Q.Should().Be(2);
        record.Complete.Should().BeFalse("the plugin vouches for its own state, the host for the handover");
    }

    [Fact]
    public async Task An_owner_whose_plugin_was_replaced_asks_the_new_one_and_vouches_for_nothing_yet()
    {
        var plugin = new FakePlugin { Complete = true };
        var reloaded = new FakePlugin { Json = "{\"state\":2}", Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var resolver = Resolver(plugin);
        var checkpointer = Checkpointer(plugin, A, resolver: resolver);
        _position = (1, null);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);
        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(1);

        Hands(resolver, reloaded);
        _position = (2, null);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        plugin.Created.Should().Be(1, "the object this session was built on is never asked again");
        reloaded.Created.Should().Be(1, "the one the host resolves now is what this owner publishes from");
        var record = await Store.ReadCheckpointAsync(Instance);
        record!.Q.Should().Be(2);
        record.Complete.Should().BeFalse("a plugin loaded again holds none of what the old one accumulated");
        checkpointer.OwnerIncomplete.Should().BeTrue();
    }

    [Fact]
    public async Task An_owner_that_rebound_keeps_publishing_but_never_vouches_again_this_session()
    {
        var plugin = new FakePlugin { Complete = true };
        var reloaded = new FakePlugin { Json = "{\"state\":2}", Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var resolver = Resolver(plugin);
        var checkpointer = Checkpointer(plugin, A, resolver: resolver);
        _position = (1, null);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);
        Hands(resolver, reloaded);

        foreach (var q in (long[])[2, 3, 4])
        {
            _position = (q, null);
            await checkpointer.CheckpointNowAsync(CancellationToken.None);
        }

        var record = await Store.ReadCheckpointAsync(Instance);
        record!.Q.Should().Be(4, "publishing is what the session lost when it gave up, and it is what it gets back");
        record.Complete.Should().BeFalse("a plugin nobody told cannot vouch, however whole it believes itself");
        checkpointer.OwnerIncomplete.Should().BeTrue();
        reloaded.Created.Should().Be(3, "every interval after the rebind publishes, not just the one that noticed it");
        checkpointer.Accepted.Should().Be(4);
    }

    [Fact]
    public async Task A_hole_the_plugin_could_not_be_told_of_is_not_made_clearable_by_a_later_one_it_could()
    {
        var plugin = new FakePlugin { Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);

        checkpointer.MarkOwnerIncomplete(pluginNotified: false);
        checkpointer.MarkOwnerIncomplete(pluginNotified: true);

        foreach (var q in (long[])[1, 2, 3])
        {
            _position = (q, null);
            await checkpointer.CheckpointNowAsync(CancellationToken.None);
        }

        checkpointer.OwnerIncomplete.Should().BeTrue("a told mark must never downgrade an untold one");
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_hole_nobody_reported_stands_over_one_the_plugin_had_already_been_told_of()
    {
        var plugin = new FakePlugin { Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);

        checkpointer.MarkOwnerIncomplete(pluginNotified: true);
        checkpointer.MarkOwnerIncomplete(pluginNotified: false);

        foreach (var q in (long[])[1, 2, 3])
        {
            _position = (q, null);
            await checkpointer.CheckpointNowAsync(CancellationToken.None);
        }

        checkpointer.OwnerIncomplete.Should().BeTrue("an untold hole outranks a told one whichever arrives first");
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_rebind_does_not_make_a_hole_the_plugin_was_never_told_of_clearable()
    {
        var plugin = new FakePlugin { Complete = true };
        var reloaded = new FakePlugin { Json = "{\"state\":2}", Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var resolver = Resolver(plugin);
        var checkpointer = Checkpointer(plugin, A, resolver: resolver);

        checkpointer.MarkOwnerIncomplete(pluginNotified: false);
        Hands(resolver, reloaded);
        foreach (var q in (long[])[1, 2, 3])
        {
            _position = (q, null);
            await checkpointer.CheckpointNowAsync(CancellationToken.None);
        }

        checkpointer.OwnerIncomplete.Should().BeTrue("a rebind must not downgrade a hole nobody was told of");
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeFalse(
            "frames the plugin never saw stay unvouched for whoever publishes next");
    }

    [Fact]
    public async Task An_owner_whose_plugin_is_between_loads_publishes_again_on_the_next_attempt()
    {
        var plugin = new FakePlugin { Complete = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var resolver = Resolver(plugin);
        var checkpointer = Checkpointer(plugin, A, resolver: resolver);
        _position = (1, null);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        resolver.ResolveCheckpointsAsync(Instance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ObservationCheckpointTarget?>((ObservationCheckpointTarget?)null));
        _position = (2, null);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);
        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(1, "nothing is published while nothing resolves");

        Hands(resolver, plugin);
        _position = (3, null);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(3,
            "a reload window is a skipped attempt, not the end of this session's checkpoints");
    }

    [Fact]
    public async Task A_checkpoint_made_while_the_handover_is_still_draining_claims_no_completeness()
    {
        var plugin = new FakePlugin { Json = "{\"state\":7}", Complete = true };
        var factory = Factory(Resolver(plugin, new RecordingConsumer()), new HangingReaders());
        var registration = await factory.ReserveAsync(Instance, A, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        await using var session = await factory.CreateAsync(registration, _ => Task.FromResult(true), _ => Task.CompletedTask,
            CancellationToken.None);
        using var run = new CancellationTokenSource();
        var running = session.RunAsync(run.Token);
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.SessionId == A, "the session opened");

        _localSessions.OwnerComplete(Instance).Should()
            .BeFalse("the view may not report a view this owner has not taken over yet");
        await session.CheckpointNowAsync(CancellationToken.None);

        var record = await Store.ReadCheckpointAsync(Instance);
        record.Should().NotBeNull();
        record!.Complete.Should().BeFalse("the plugin has not been handed its predecessor's tail yet");

        await run.CancelAsync();
        await session.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);
    }

    [Fact]
    public async Task A_plugin_that_throws_is_logged_once_and_asked_again_at_the_next_interval()
    {
        var plugin = new FakePlugin { Throws = true };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A);

        _position = (1, null);
        _time.Advance(TimeSpan.FromMinutes(5));
        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(1);

        await checkpointer.TickAsync(CancellationToken.None);
        plugin.Created.Should().Be(1, "a failed attempt still costs its interval");

        _time.Advance(TimeSpan.FromMinutes(5));
        await checkpointer.TickAsync(CancellationToken.None);

        plugin.Created.Should().Be(2, "the next interval asks again");
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
        _logger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1, "one report covers a plugin that keeps failing");
    }

    [Fact]
    public async Task The_cadence_publishes_on_its_own_while_the_owner_keeps_completing_work()
    {
        var plugin = new FakePlugin();
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var checkpointer = Checkpointer(plugin, A, checkpointIntervalSeconds: 5);
        _position = (6, null);
        using var stopping = new CancellationTokenSource();
        var running = checkpointer.RunAsync(stopping.Token);
        _time.Advance(TimeSpan.FromMinutes(5));

        await EventuallyAsync(async () => (await Store.ReadCheckpointAsync(Instance))?.Q == 6, "the cadence published one");

        await stopping.CancelAsync();
        await running.WaitAsync(Deadline);
    }

    [Fact]
    public async Task The_cadence_outlives_an_install_and_goes_on_publishing_from_the_plugin_that_replaced_it()
    {
        var plugin = new FakePlugin();
        var reloaded = new FakePlugin { Json = "{\"state\":9}" };
        await Store.OpenAsync(Instance, A, null, Replicating.Opt, force: false);
        var resolver = Resolver(plugin);
        var checkpointer = Checkpointer(plugin, A, checkpointIntervalSeconds: 5, resolver: resolver);
        _position = (6, null);
        using var stopping = new CancellationTokenSource();
        var running = checkpointer.RunAsync(stopping.Token);
        _time.Advance(TimeSpan.FromMinutes(5));
        await EventuallyAsync(async () => (await Store.ReadCheckpointAsync(Instance))?.Q == 6, "the cadence published one");

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.ResolveCheckpointsAsync(Instance, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            asked.TrySetResult();
            return new ValueTask<ObservationCheckpointTarget?>((ObservationCheckpointTarget?)null);
        });
        _position = (7, null);
        _time.Advance(TimeSpan.FromMinutes(5));
        await asked.Task.WaitAsync(Deadline);
        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(6, "nothing publishes while nothing resolves");

        Hands(resolver, reloaded);
        _position = (8, null);
        _time.Advance(TimeSpan.FromMinutes(5));

        await EventuallyAsync(async () => (await Store.ReadCheckpointAsync(Instance))?.Q == 8,
            "the loop is still there at the other end of the window, which is what the incident lost");
        reloaded.Created.Should().BeGreaterThan(0, "the cadence asks the object the host resolves now");

        _position = (9, null);
        _time.Advance(TimeSpan.FromMinutes(5));

        await EventuallyAsync(async () => (await Store.ReadCheckpointAsync(Instance))?.Q == 9,
            "the interval after the one that rebound still comes");

        await stopping.CancelAsync();
        await running.WaitAsync(Deadline);
    }

    [Fact]
    public async Task The_session_the_factory_builds_publishes_the_checkpoint_the_handover_asks_for()
    {
        var plugin = new FakePlugin { Json = "{\"state\":7}", Complete = true };
        var factory = Factory(Resolver(plugin));
        var registration = await factory.ReserveAsync(Instance, A, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        await using var session = await factory.CreateAsync(registration, _ => Task.FromResult(true), _ => Task.CompletedTask,
            CancellationToken.None);
        using var run = new CancellationTokenSource();
        var running = session.RunAsync(run.Token);
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.SessionId == A, "the session opened");

        await session.CheckpointNowAsync(CancellationToken.None);
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeTrue();

        await run.CancelAsync();
        await session.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_frame_abandoned_before_the_sink_ran_caps_every_later_checkpoint_below_it_and_claims_no_completeness(
        bool handover)
    {
        var plugin = new FakePlugin { Json = "{\"state\":7}", Complete = true };
        var consumer = new RecordingConsumer();
        var factory = Factory(handover ? Resolver(plugin, consumer) : Resolver(plugin));
        var registration = await factory.ReserveAsync(Instance, A, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        await using var session = await factory.CreateAsync(registration, _ => Task.FromResult(true), _ => Task.CompletedTask,
            CancellationToken.None);
        using var run = new CancellationTokenSource();
        var running = session.RunAsync(run.Token);
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.SessionId == A, "the session opened");
        if (handover)
            await EventuallyAsync(() => Task.FromResult(consumer.Gaps.Any()), "the handover concluded");

        var applied = session.Assign(State("m1"), DateTimeOffset.UnixEpoch);
        session.Completed(applied);
        await session.CheckpointNowAsync(CancellationToken.None);
        await session.CheckpointNowAsync(CancellationToken.None);
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeTrue("the owner vouches for what it applied");

        var abandoned = session.Assign(State("m2"), DateTimeOffset.UnixEpoch);
        session.Abandoned(abandoned);
        session.Completed(session.Assign(State("m3"), DateTimeOffset.UnixEpoch));

        _localSessions.OwnerComplete(Instance).Should().BeFalse("the plugin never saw a frame this owner acked");
        _localSessions.Produced(Instance, A, applied).Should().BeTrue("what the plugin applied is never handed back");
        _localSessions.Produced(Instance, A, abandoned).Should().BeFalse(
            "with or without a handover the hole is reported as a dropped buffer is, so a recovery may deliver the frame");
        await session.CheckpointNowAsync(CancellationToken.None);
        var record = (await Store.ReadCheckpointAsync(Instance))!;
        record.Q.Should().BeLessThan(abandoned, "no checkpoint of this session may claim the frame the plugin never saw");
        record.Complete.Should().BeFalse();

        await run.CancelAsync();
        await session.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);
    }

    [Fact]
    public async Task A_checkpoint_after_a_dropped_handover_buffer_claims_neither_completeness_nor_the_dropped_sequence()
    {
        var plugin = new FakePlugin { Json = "{\"state\":7}", Complete = true };
        var factory = Factory(Resolver(plugin, new RecordingConsumer()), new HangingReaders());
        var registration = await factory.ReserveAsync(Instance, A, TimeProvider.System.GetTimestamp(), CancellationToken.None);
        await using var session = await factory.CreateAsync(registration, _ => Task.FromResult(true), _ => Task.CompletedTask,
            CancellationToken.None);

        var held = session.Assign(State("m1"), DateTimeOffset.UnixEpoch);
        (await session.TryBufferAsync(State("m1"), held, () => Task.CompletedTask)).Should().BeTrue();
        using var run = new CancellationTokenSource();
        var running = session.RunAsync(run.Token);
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.SessionId == A, "the session opened");
        var dispatched = session.Assign(State("m2"), DateTimeOffset.UnixEpoch);
        session.Completed(dispatched);
        await run.CancelAsync();
        await session.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);

        await session.CheckpointNowAsync(CancellationToken.None);

        var record = await Store.ReadCheckpointAsync(Instance);
        record.Should().NotBeNull();
        record!.Q.Should().BeLessThan(held, "the plugin never saw the frame that took that sequence number");
        record.Complete.Should().BeFalse("frames this owner acked never reached its plugin");
    }

    private async Task HintAsync()
    {
        await Task.Delay(5);
        (await Store.RequestCheckpointAsync(Instance, TimeSpan.Zero)).Should().BeTrue();
    }

    private ObservationCheckpointer Checkpointer(FakePlugin plugin, Guid sessionId,
        Func<(long Q, StreamId? ResumeId)>? position = null, int checkpointIntervalSeconds = 60,
        long perStreamBudgetBytes = 64 * MiB, IObservationOptInResolver? resolver = null)
    {
        var options = Tuned(checkpointIntervalSeconds, perStreamBudgetBytes);
        _gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System,
            _probe.Metrics, NullLogger<ObservationDispatchGate>.Instance);
        return new ObservationCheckpointer(new WorkloadInstanceRef(Instance, WorkloadId), sessionId,
            new ObservationCheckpointTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, 0, plugin),
            resolver ?? Resolver(plugin), position ?? (() => _position), Store, Shares(options), _gate, options, _time,
            _probe.Metrics, _logger);
    }

    private ObservationInstanceReader Reader(RecordingConsumer consumer, IAdapterObservationCheckpointSource plugin)
    {
        var options = Tuned();
        _gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System,
            _probe.Metrics, NullLogger<ObservationDispatchGate>.Instance);
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolveObservationConsumer(Instance).Returns(consumer);
        router.ResolvePluginIncarnation(Instance).Returns(
            new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(consumer, plugin), 0));
        return new ObservationInstanceReader(new WorkloadInstanceRef(Instance, WorkloadId), Replicating.Opt, Instance, 0, true, router,
            Store, _localSessions, _gate, new ObservationPresence(Substitute.For<IWorkloadSessionRegistry>(), TimeProvider.System),
            new ObservationProcessBudget(options.ReaderQueueProcessBytes), options, _time, _probe.Metrics,
            NullLogger.Instance);
    }

    private IObservationOptInResolver Resolver(FakePlugin plugin, IAdapterObservationConsumer? consumer = null)
    {
        var resolver = Substitute.For<IObservationOptInResolver>();
        resolver.ResolveAsync(Instance, Arg.Any<CancellationToken>()).Returns(new ValueTask<ObservationOptIn>(Replicating));
        resolver.ResolveCheckpointsAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationCheckpointTarget?>(
                new ObservationCheckpointTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, _pluginIncarnation, plugin)));
        if (consumer is not null)
            resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>()).Returns(
                new ValueTask<ObservationConsumerTarget?>(
                    new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, _pluginIncarnation, consumer)));
        return resolver;
    }

    private void Hands(IObservationOptInResolver resolver, IAdapterObservationCheckpointSource source)
    {
        _pluginIncarnation++;
        resolver.ResolveCheckpointsAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationCheckpointTarget?>(
                new ObservationCheckpointTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, _pluginIncarnation, source)));
    }

    private static SessionEnvelope State(string messageId) =>
        new(messageId, SessionFrameType.Data, JsonDocument.Parse("{\"v\":1}").RootElement, "k");

    private ObservationSessionFactory Factory(IObservationOptInResolver resolver, IObservationReaders? readers = null)
    {
        var options = Tuned();
        var wrapped = Options.Create(options);
        _gate = new ObservationDispatchGate(wrapped, TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance);
        var mode = ObservationReplicationTestMode.Create(true);
        return new ObservationSessionFactory(mode, wrapped, _localSessions, TimeProvider.System, NullLoggerFactory.Instance,
            () => new ObservationReplicationServices(Store, Shares(options), _gate, resolver,
                readers ?? Substitute.For<IObservationReaders>(), ObservationTestTelemetry.Metrics(),
                NoObservationAppendHints.Instance));
    }

    private sealed class HangingReaders : IObservationReaders
    {
        public ObservationInstanceReader? Find(Guid instanceId) => null;

        public Task RefreshNowAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

        public async Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct)
        {
            await RefreshNowAsync(ct).ConfigureAwait(false);
            return true;
        }
    }

    private static ObservationShareProvider Shares(WorkloadObservationReplicationOptions options) =>
        new(_ => Task.FromResult(1L), Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);

    private static WorkloadObservationReplicationOptions Tuned(int checkpointIntervalSeconds = 60,
        long perStreamBudgetBytes = 64 * MiB) => new()
    {
        TotalBudgetBytes = 64 * MiB,
        PerStreamBudgetBytes = perStreamBudgetBytes,
        CheckpointIntervalSeconds = checkpointIntervalSeconds,
        BatchIntervalMilliseconds = 5,
        HeartbeatIntervalMilliseconds = 50,
        OpenRetryMilliseconds = 20,
        HandoverGraceMilliseconds = 300,
        CloseFlushMilliseconds = 2_000,
    };

    private async Task<WriterHandle> OpenWriterAsync(Guid sessionId)
    {
        var options = Tuned();
        var writer = new ObservationSessionWriter(Instance, ObservationTestTelemetry.Workload, sessionId, Replicating, Store, Shares(options),
            new ObservationWriteQueue(options.WriterQueueBytes, new ObservationProcessBudget(options.WriterQueueProcessBytes)),
            options, _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System,
            TimeProvider.System.GetTimestamp(), null, NoObservationAppendHints.Instance, ObservationTestTelemetry.Metrics(), NullLogger.Instance);
        var handle = new WriterHandle(writer);
        await writer.WaitForStateAsync(ObservationWriterState.Open, CancellationToken.None).WaitAsync(Deadline);
        return handle;
    }

    private static bool IsInstanceId(string value) => Guid.TryParse(value, out _);

    private async Task PumpAsync(ObservationInstanceReader reader, Func<bool> until)
    {
        for (var round = 0; round < 400 && !until(); round++)
        {
            var batch = await Store.ReadCursorsAsync([Instance]);
            var polledAt = _time.GetTimestamp();
            await reader.PollAsync(batch.Cursors[Instance], batch.RedisTime, polledAt, 100, CancellationToken.None);
            if (!until()) await Task.Delay(25);
        }

        until().Should().BeTrue("the reader should have caught up with the owner");
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(20);
        }
    }

    private sealed class WriterHandle : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        private long _assigned;

        public WriterHandle(ObservationSessionWriter writer)
        {
            Writer = writer;
            _ = writer.RunAsync(_stopping.Token);
        }

        public ObservationSessionWriter Writer { get; }

        public void AssignAndComplete(string messageId)
        {
            var n = Interlocked.Increment(ref _assigned);
            Writer.Completed(Writer.Assign("k", messageId, 1_726_531_200_000 + n, Encoding.UTF8.GetBytes($"{{\"v\":{n}}}")));
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await Writer.DisposeAsync();
            _stopping.Dispose();
        }
    }

    private sealed class FakePlugin : IAdapterObservationCheckpointSource
    {
        private readonly ConcurrentQueue<string> _restores = new();
        private int _created;

        public string? Json { get; init; } = "{\"state\":1}";
        public bool Complete { get; init; }
        public bool Throws { get; init; }
        public Action? OnCreate { get; set; }

        public int Created => Volatile.Read(ref _created);
        public IReadOnlyList<string> Restores => _restores.ToList();

        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
        {
            Interlocked.Increment(ref _created);
            OnCreate?.Invoke();
            if (Throws) throw new InvalidOperationException("the plugin cannot serialise its state");
            return ValueTask.FromResult(Json is null ? null : new AdapterObservationCheckpoint(Json, Complete));
        }

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
        {
            _restores.Enqueue(checkpointJson);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingConsumer : IAdapterObservationConsumer
    {
        private readonly ConcurrentQueue<AdapterObservation> _observations = new();
        private readonly ConcurrentQueue<AdapterObservationGap> _gaps = new();

        public IReadOnlyList<AdapterObservation> Observations => _observations.ToList();
        public IReadOnlyList<AdapterObservationGap> Gaps => _gaps.ToList();

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "k" };
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            _observations.Enqueue(observation);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
        {
            _gaps.Enqueue(gap);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries => _entries.ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
