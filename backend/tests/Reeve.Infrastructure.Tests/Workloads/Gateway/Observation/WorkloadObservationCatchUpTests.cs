using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class WorkloadObservationCatchUpTests
{
    private const string WorkloadId = "wl-1";
    private const string LocalOpt = "local-opt";
    private const string CheckpointText = "{\"state\":1}";
    private static readonly TimeSpan Timeout = TimeSpan.FromDays(1);
    private static readonly Guid Plugin = Guid.NewGuid();
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly Guid FirstSession = Guid.NewGuid();
    private static readonly Guid SecondSession = Guid.NewGuid();

    [Fact]
    public async Task A_catch_up_does_not_answer_while_a_frame_it_read_is_still_being_delivered()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 2);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));

        var catchUp = rig.CatchUp();
        await rig.Consumer.StartedAsync(FirstSession, 2);
        await rig.StepAsync(catchUp, 3);

        catchUp.IsCompleted.Should().BeFalse("the plugin is still applying the first frame the catch-up read");
        rig.Consumer.Finished.Should().BeEmpty();
        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        (await rig.DriveAsync(catchUp)).Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_catch_up_answers_once_the_last_frame_up_to_the_cursor_was_delivered()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 3);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));

        var catchUp = rig.CatchUp();
        await rig.Consumer.StartedAsync(FirstSession, 3);
        await rig.StepAsync(catchUp, 2);
        catchUp.IsCompleted.Should().BeFalse("the last frame up to the cursor is not applied yet");
        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        var caught = await rig.DriveAsync(catchUp);

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue();
        rig.Consumer.Finished.Should().Equal([(FirstSession, 2L), (FirstSession, 3L)]);
    }

    [Fact]
    public async Task A_catch_up_answers_at_its_timeout_when_the_consumer_never_finishes()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 2);
        rig.Script.Add(rig.Data(FirstSession, 2));

        var catchUp = rig.CatchUp();
        await rig.Consumer.StartedAsync(FirstSession, 2);
        await rig.StepAsync(catchUp, 1);
        catchUp.IsCompleted.Should().BeFalse("the timeout has not elapsed and the frame is not applied");
        rig.Time.Advance(Timeout);
        var caught = await catchUp.GuardedAsync("the catch-up to end at its timeout");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the wait ended at its timeout with a frame still unapplied");
        rig.Consumer.Finished.Should().BeEmpty("the consumer never finished, so the wait ended at the timeout");
        rig.Consumer.Release();
    }

    [Fact]
    public async Task A_frame_that_is_read_and_not_deliverable_does_not_hold_a_catch_up()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        using var local = rig.LocalSessions.Enter(Instance, Guid.NewGuid());
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));

        var caught = await rig.CatchUp().GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        rig.Consumer.Started.Should().BeEmpty("a frame this replica may not deliver never reaches the plugin");
    }

    [Fact]
    public async Task A_catch_up_in_a_new_session_does_not_take_the_old_sessions_number_for_applied()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3), rig.Data(FirstSession, 4), rig.Data(FirstSession, 5));
        await rig.DriveAsync(rig.CatchUp());
        rig.Consumer.Hold(SecondSession, 1);
        rig.Script.Add(rig.Open(SecondSession, FirstSession, 5), rig.Data(SecondSession, 1));

        var catchUp = rig.CatchUp();
        await rig.Consumer.StartedAsync(SecondSession, 1);
        await rig.StepAsync(catchUp, 2);

        catchUp.IsCompleted.Should().BeFalse("the old session's fifth frame says nothing about the new session's first");
        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(SecondSession, 1);
        await rig.DriveAsync(catchUp);
        rig.Consumer.Finished.Should().Contain((SecondSession, 1L));
    }

    [Fact]
    public async Task A_catch_up_after_a_restore_answers_from_the_checkpoints_position()
    {
        await using var rig = new Rig();
        await rig.StartAsync();

        var caught = await rig.CatchUp().GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue();
        rig.Consumer.Started.Should().BeEmpty("the checkpoint already holds what the cursor stands at");
    }

    [Fact]
    public async Task A_catch_up_over_a_frame_the_plugin_threw_on_is_not_complete()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 3, fail: true);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));

        var catchUp = rig.CatchUp();
        await rig.Consumer.StartedAsync(FirstSession, 3);
        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        var caught = await rig.DriveAsync(catchUp);

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the plugin never applied the third frame, and the answer says so");
    }

    [Fact]
    public async Task A_catch_up_with_no_time_over_unapplied_frames_is_not_complete()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 2);
        rig.Script.Add(rig.Data(FirstSession, 2));
        await rig.PollAsync();
        await rig.Consumer.StartedAsync(FirstSession, 2);

        var caught = await rig.CatchUp(TimeSpan.Zero).GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the plugin has not applied the frame the owner had assigned");
    }

    [Fact]
    public async Task A_catch_up_with_no_time_over_nothing_outstanding_answers_the_status()
    {
        await using var rig = new Rig();
        await rig.StartAsync();

        var caught = await rig.CatchUp(TimeSpan.Zero).GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue("the checkpoint already holds what the cursor stands at");
    }

    [Fact]
    public async Task A_catch_up_is_not_complete_while_a_round_that_folded_the_plugins_failure_has_not_published()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 3, fail: true);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));
        await rig.PollAsync();
        await rig.Consumer.StartedAsync(FirstSession, 3);
        rig.Reader.Status.Applied.Should().NotBe(new ObservationPosition(FirstSession, 3),
            "the status of the arranging poll was published while the plugin still held the third frame");
        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(FirstSession, 3), because: "the plugin's delivery ended");
        var round = await rig.HoldRoundAsync();
        rig.Reader.LossPending.Should().BeFalse("the round has folded the failure and not yet published it");

        var polled = rig.ArmPollSignal();
        var catchUp = rig.CatchUp();
        await Task.WhenAny(catchUp, polled).GuardedAsync("the catch-up to answer or to ask for a poll");
        await round.CompleteAsync();
        var caught = await catchUp.GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the plugin threw on the third frame and the answer says so");
    }

    [Fact]
    public async Task A_catch_up_whose_status_holds_the_cursor_over_a_failed_frame_not_yet_folded_answers_at_once_and_is_not_complete()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.FailAt(FirstSession, 3);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));
        await rig.PollAsync();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(FirstSession, 3), because: "the plugin's delivery ended");
        await rig.Reader.ApplyReadAsync([], 100, CancellationToken.None);
        rig.Reader.LossPending.Should().BeTrue("no round has folded the failure yet");
        rig.Reader.Status.Applied.Should().Be(new ObservationPosition(FirstSession, 3), "the status already holds the cursor's position");
        var pollsBefore = rig.Polls;

        var caught = await rig.CatchUp().GuardedAsync("the catch-up to answer at once");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the plugin threw on the third frame and nothing has recovered it yet");
        rig.Polls.Should().Be(pollsBefore, "the published status already reached the cursor, so the catch-up asks for no poll");
    }

    [Fact]
    public async Task A_restore_from_a_recovery_takes_the_applied_position_back_to_the_checkpoints()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.FailAt(FirstSession, 3);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3), rig.Data(FirstSession, 4), rig.Data(FirstSession, 5));
        await rig.PollAsync();
        await rig.Consumer.EndedAsync(FirstSession, 5);
        await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(FirstSession, 5), because: "the plugin's deliveries ended");
        rig.CheckpointAt(FirstSession, 3, new StreamId(22, 0));

        await rig.PollAsync();

        rig.Reader.LastQ.Should().Be(3, "the reader restored the checkpoint that holds the frame the plugin failed on");
        rig.Reader.Applied.Should().Be(new ObservationPosition(FirstSession, 3),
            "the plugin was handed the checkpoint, so it holds nothing after it");
    }

    [Fact]
    public async Task A_catch_up_is_not_complete_while_a_restore_in_its_closing_poll_holds_the_applied_position_below_the_cursor()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.ArrangeAFailedFrameAndAStatusBelowTheCursorAsync();
        rig.CheckpointAt(FirstSession, 3, new StreamId(22, 0));

        var caught = await rig.DriveAsync(rig.CatchUp());

        if (caught.Complete)
            rig.Reader.Applied.Should().Be(new ObservationPosition(FirstSession, 5),
                "the answer vouches for the frames up to the cursor, and the restore took the plugin back to the checkpoint");
        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeTrue("the frames after the checkpoint were read again and applied");
        rig.Reader.Applied.Should().Be(new ObservationPosition(FirstSession, 5));
        rig.Consumer.Finished.Should().EndWith([(FirstSession, 4L), (FirstSession, 5L)]);
    }

    [Fact]
    public async Task A_catch_up_whose_poll_restores_in_a_second_round_answers_complete_only_over_the_re_read_frames()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.ArrangeAFailedFrameAndAStatusBelowTheCursorAsync();
        rig.RestoreInARoundAfterTheNextPoll(FirstSession, 3, new StreamId(22, 0));

        var caught = await rig.DriveAsync(rig.CatchUp());

        if (caught.Complete)
            rig.Reader.Applied.Should().Be(new ObservationPosition(FirstSession, 5),
                "the round after the closing poll restored the checkpoint and took the plugin back to it");
        caught.Complete.Should().BeTrue("the frames after the checkpoint were read again and applied");
        rig.Reader.Applied.Should().Be(new ObservationPosition(FirstSession, 5));
        rig.Consumer.Finished.Should().EndWith([(FirstSession, 4L), (FirstSession, 5L)]);
    }

    [Fact]
    public async Task A_catch_up_is_not_complete_over_a_re_read_frame_the_plugin_threw_on_after_the_wait_ended()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.OpenAnObserverGapAtTheCursorAsync();
        rig.BetweenWaitAndAnswer(async () =>
        {
            rig.Consumer.Hold(FirstSession, 4, fail: true);
            await rig.RestoreAsync(FirstSession, 3, new StreamId(22, 0));
            await rig.PollAsync();
            await Spin.UntilAsync(() => rig.Consumer.Started.Count(frame => frame == (FirstSession, 4L)) == 2,
                because: "the plugin began the re-read frame");
            rig.Consumer.Release();
            await rig.Consumer.EndedAsync(FirstSession, 5);
            await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(FirstSession, 5),
                because: "the plugin's deliveries of the re-read frames ended");
            await rig.FoldTheFailureWithoutPublishingAsync();
        });

        var caught = await rig.DriveAsync(rig.CatchUp());

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the plugin threw on the fourth frame after the restore, and no status says so yet");
    }

    [Fact]
    public async Task A_catch_up_is_not_complete_over_a_re_read_frame_the_reader_lost_at_the_enqueue_after_the_wait_ended()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.OpenAnObserverGapAtTheCursorAsync();
        Task? lostRound = null;
        rig.BetweenWaitAndAnswer(async () =>
        {
            await rig.RestoreAsync(FirstSession, 3, new StreamId(22, 0));
            rig.ExhaustTheProcessBudget();
            var held = rig.HoldTheNextCheckpointRead();
            lostRound = rig.PollAsync();
            await held.GuardedAsync("the round to reach its checkpoint read");
            await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(FirstSession, 5),
                because: "the dispatch handed over the overflow gap and took the position to what was read");
        });

        var caught = await rig.DriveAsync(rig.CatchUp());
        rig.ReleaseTheCheckpointRead();
        await lostRound!.GuardedAsync("the held round to publish");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the reader lost the fourth frame at the enqueue, and no status says so yet");
    }

    [Fact]
    public async Task A_catch_up_polls_once_to_read_none_while_the_plugin_applies_and_once_to_publish_what_it_applied()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(FirstSession, 3);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));

        var catchUp = rig.CatchUp();
        await rig.Consumer.StartedAsync(FirstSession, 3);
        await rig.StepAsync(catchUp, 5);
        catchUp.IsCompleted.Should().BeFalse("the plugin is still applying the last frame");
        rig.Polls.Should().Be(2, "the start and the one poll that read the frames; waiting makes none");
        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        var caught = await rig.DriveAsync(catchUp);

        caught.Complete.Should().BeTrue();
        rig.Polls.Should().Be(3, "one more poll published the position the plugin reached");
    }

    [Fact]
    public async Task A_status_published_while_a_failure_of_the_plugin_is_pending_is_not_complete_and_carries_the_position()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Reader.Status.Complete.Should().BeTrue("the checkpoint holds what the cursor stands at");
        rig.Consumer.FailAt(FirstSession, 3);
        rig.Script.Add(rig.Data(FirstSession, 2), rig.Data(FirstSession, 3));
        await rig.PollAsync();
        await rig.Consumer.EndedAsync(FirstSession, 3);
        await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(FirstSession, 3), because: "the plugin's delivery ended");

        await rig.Reader.ApplyReadAsync([], 100, CancellationToken.None);

        rig.Reader.LossPending.Should().BeTrue("the round has not folded the failure yet");
        rig.Reader.Status.Complete.Should().BeFalse("a frame up to the published position was thrown on");
        rig.Reader.Status.Applied.Should().Be(new ObservationPosition(FirstSession, 3));

        await rig.PollAsync();

        rig.Reader.LossPending.Should().BeFalse();
        rig.Reader.Status.Complete.Should().BeFalse("the failure is now a gap of the follower");
        rig.Reader.Status.OpenGapReason.Should().Be(ObservationGapReason.ObserverFailed);
        rig.Reader.Status.Applied.Should().Be(new ObservationPosition(FirstSession, 3));
    }

    [Fact]
    public async Task A_catch_up_whose_cursor_cannot_be_read_is_not_complete()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.CursorReadFails();

        var caught = await rig.CatchUp().GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the catch-up could not read the cursor it was to reach");
    }

    [Fact]
    public async Task A_catch_up_with_no_cursor_to_read_is_not_complete()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.CursorIsMissing();

        var caught = await rig.CatchUp().GuardedAsync("the catch-up to answer");

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.Complete.Should().BeFalse("the owner has no cursor the catch-up could reach");
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ObservationMetrics _metrics = ObservationTestTelemetry.Metrics();
        private readonly Lock _checkpointLock = new();
        private (Guid Session, long Q, StreamId ResumeId) _checkpoint = (FirstSession, 1, new StreamId(10, 0));
        private long _next = 20;
        private int _looks;
        private int _polls;
        private int _localityCalls;
        private long _exhausted;
        private Func<Task>? _beforeAnswer;
        private TaskCompletionSource<HashEntry[]>? _checkpointRead;
        private TaskCompletionSource _checkpointReadReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CursorMode _cursorMode;

        public Rig()
        {
            Consumer = new GatedConsumer();
            var checkpoints = Substitute.For<IAdapterObservationCheckpointSource>();
            var router = Substitute.For<IPluginDataFrameRouter>();
            router.ResolvePluginIncarnation(Plugin).Returns(
                new PluginIncarnation(ObservationTestPlugin.Of(Consumer, checkpoints), 1));
            LocalSessions = new ObservationLocalSessions(Time);
            var options = new WorkloadObservationReplicationOptions();
            Budget = new ObservationProcessBudget(options.ReaderQueueProcessBytes);
            Reader = new ObservationInstanceReader(
                new Reeve.PluginAbstractions.WorkloadInstanceRef(Instance, WorkloadId),
                LocalOpt,
                Plugin,
                1,
                true,
                router,
                new RedisObservationStore(Multiplexer(), _metrics, NullLogger<RedisObservationStore>.Instance),
                LocalSessions,
                new ObservationDispatchGate(Options.Create(options), Time, _metrics, NullLogger<ObservationDispatchGate>.Instance),
                new ObservationPresence(Substitute.For<IWorkloadSessionRegistry>(), Time),
                Budget,
                options,
                Time,
                _metrics,
                NullLogger.Instance);
            Script = new EntryScript();
            Views = new ScriptedReaders(this);
            var store = Substitute.For<IObservationViewStore>();
            store.ReadCursorsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns(_ => _cursorMode switch
            {
                CursorMode.Fails => Task.FromException<ObservationCursorBatch>(new InvalidOperationException("Redis is gone.")),
                CursorMode.Missing => Task.FromResult(new ObservationCursorBatch(new Dictionary<Guid, ObservationCursor?>(), RedisTime)),
                _ => Task.FromResult(new ObservationCursorBatch(
                    new Dictionary<Guid, ObservationCursor?> { [Instance] = Cursor() }, RedisTime)),
            });
            var repository = Substitute.For<IWorkloadInstanceRepository>();
            repository.ListByPluginInstanceAsync(Plugin, Arg.Any<CancellationToken>()).Returns(
                Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                    [WorkloadInstance.Create(Instance, Plugin, "acme.test", WorkloadId, DateTimeOffset.UnixEpoch)]));
            var sessions = Substitute.For<IWorkloadSessionRegistry>();
            sessions.GetLocalityAsync(Instance, Arg.Any<CancellationToken>()).Returns(_ => LocalityAsync());
            View = new WorkloadObservationView(Plugin, repository, new ObservationViewServices(
                ObservationReplicationTestMode.Create(true), sessions, () => Views, store, LocalSessions, Time,
                NullLogger.Instance, _ => false));
        }

        public ObservedTimeProvider Time { get; } = new();

        public ObservationProcessBudget Budget { get; }

        public GatedConsumer Consumer { get; }

        public ObservationLocalSessions LocalSessions { get; }

        public ObservationInstanceReader Reader { get; }

        public EntryScript Script { get; }

        public WorkloadObservationView View { get; }

        private IObservationReaderViews Views { get; }

        private ScriptedReaders Scripted => (ScriptedReaders)Views;

        private static DateTimeOffset RedisTime => DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(1);

        public ObservationStreamEntry Data(Guid session, long q) =>
            new(new StreamId(++_next, 0), ObservationEntryKind.Data, session, q, "vendor.frame", $"msg-{_next}", 1,
                ObservationDrop.None, "{}", null);

        public ObservationStreamEntry Open(Guid session, Guid prior, long priorLastQ) =>
            new(new StreamId(++_next, 0), ObservationEntryKind.Open, session, 0, string.Empty, string.Empty, 1,
                ObservationDrop.None, null, new ObservationMarker(prior, priorLastQ, true, LocalOpt, 0));

        public async Task StartAsync() => await Views.PollNowAsync(Instance, CancellationToken.None).GuardedAsync("the reader to start");

        public int Polls => Volatile.Read(ref _polls);

        public Task PollAsync() => Views.PollNowAsync(Instance, CancellationToken.None).GuardedAsync("a poll");

        public void CheckpointAt(Guid session, long q, StreamId resumeId)
        {
            lock (_checkpointLock) _checkpoint = (session, q, resumeId);
        }

        public void CursorReadFails() => _cursorMode = CursorMode.Fails;

        public void CursorIsMissing() => _cursorMode = CursorMode.Missing;

        public void RestoreInARoundAfterTheNextPoll(Guid session, long q, StreamId resumeId) =>
            Scripted.RestoreInARoundAfterTheNextPoll(() =>
            {
                CheckpointAt(session, q, resumeId);
                Reader.ReportOwnerHole();
            });

        public Task ArmPollSignal() => Scripted.ArmPollSignal();

        public void BetweenWaitAndAnswer(Func<Task> rounds) => Volatile.Write(ref _beforeAnswer, rounds);

        public async Task ArrangeAFailedFrameAndAStatusBelowTheCursorAsync()
        {
            Consumer.FailAt(FirstSession, 3);
            Consumer.Hold(FirstSession, 5);
            Script.Add(Data(FirstSession, 2), Data(FirstSession, 3), Data(FirstSession, 4), Data(FirstSession, 5));
            await PollAsync();
            await Consumer.StartedAsync(FirstSession, 5);
            Reader.Status.Applied.Should().NotBe(new ObservationPosition(FirstSession, 5),
                "the status of the arranging poll was published while the plugin still held the last frame");
            Consumer.Release();
            await Consumer.EndedAsync(FirstSession, 5);
            await Spin.UntilAsync(() => Reader.Applied == new ObservationPosition(FirstSession, 5),
                because: "the plugin's deliveries ended");
        }

        public async Task OpenAnObserverGapAtTheCursorAsync()
        {
            Consumer.FailAt(FirstSession, 3);
            Script.Add(Data(FirstSession, 2), Data(FirstSession, 3), Data(FirstSession, 4), Data(FirstSession, 5));
            await PollAsync();
            await Consumer.EndedAsync(FirstSession, 5);
            await Spin.UntilAsync(() => Reader.Applied == new ObservationPosition(FirstSession, 5),
                because: "the plugin's deliveries ended");
            await PollAsync();
            Reader.LossPending.Should().BeFalse("the poll folded the failure");
            Reader.Status.OpenGapReason.Should().Be(ObservationGapReason.ObserverFailed);
        }

        public async Task RestoreAsync(Guid session, long q, StreamId resumeId)
        {
            CheckpointAt(session, q, resumeId);
            Reader.ReportOwnerHole();
            await PollAsync();
        }

        public Task FoldTheFailureWithoutPublishingAsync() => Scripted.FoldWithoutPublishingAsync();

        public void ExhaustTheProcessBudget()
        {
            _exhausted = Budget.CapacityBytes - Budget.UsedBytes;
            Budget.TryReserve(_exhausted).Should().BeTrue();
        }

        public Task HoldTheNextCheckpointRead()
        {
            _checkpointReadReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _checkpointRead, new TaskCompletionSource<HashEntry[]>(TaskCreationOptions.RunContinuationsAsynchronously));
            return _checkpointReadReached.Task;
        }

        public void ReleaseTheCheckpointRead()
        {
            Budget.Release(_exhausted);
            Interlocked.Exchange(ref _checkpointRead, null)?.TrySetResult(CheckpointEntries());
        }

        private async ValueTask<WorkloadSessionLocality> LocalityAsync()
        {
            if (Interlocked.Increment(ref _localityCalls) == 2 && Interlocked.Exchange(ref _beforeAnswer, null) is { } rounds)
                await rounds();
            return WorkloadSessionLocality.Remote;
        }

        public Task<HeldRound> HoldRoundAsync() => Scripted.HoldRoundAsync();

        public Task<ObservationFreshness> CatchUp(TimeSpan? timeout = null)
        {
            _looks = Time.CreatedCount(WorkloadObservationView.CatchUpNudge);
            _localityCalls = 0;
            return View.CatchUpAsync(Instance, timeout ?? Timeout).AsTask();
        }

        public async Task StepAsync(Task waiting, int steps)
        {
            for (var step = 0; step < steps && !waiting.IsCompleted; step++)
            {
                await Task.WhenAny(waiting, Time.WaitForTimerAsync(WorkloadObservationView.CatchUpNudge, _looks + 1))
                    .GuardedAsync("the catch-up to wait for its next look");
                if (waiting.IsCompleted) continue;
                _looks++;
                Time.Advance(WorkloadObservationView.CatchUpNudge);
            }
        }

        public Task<ObservationFreshness> DriveAsync(Task<ObservationFreshness> catchUp) =>
            DriveToTheAnswerAsync(catchUp).GuardedAsync("the catch-up to answer");

        private async Task<ObservationFreshness> DriveToTheAnswerAsync(Task<ObservationFreshness> catchUp)
        {
            while (!catchUp.IsCompleted)
            {
                await Spin.UntilAsync(() => catchUp.IsCompleted || DispatchHasCaughtUp(), LeaseCluster.Guard,
                    "the dispatch to apply every frame the reader read, or the catch-up to answer");
                await StepAsync(catchUp, 1);
            }

            return await catchUp;
        }

        private bool DispatchHasCaughtUp() => Reader.Applied == new ObservationPosition(Reader.CurrentSession, Reader.LastQ);

        public ObservationCursor Cursor()
        {
            var last = Script.Last;
            return new ObservationCursor(last?.Session ?? FirstSession, 1, new StreamId(10, 0), last?.Id ?? new StreamId(10, 0),
                last?.Q ?? 1, last?.Q ?? 1, DateTimeOffset.UnixEpoch, false, null, null, string.Empty, string.Empty, null,
                string.Empty, 262144, LocalOpt, 0);
        }

        public async ValueTask DisposeAsync()
        {
            Consumer.Release();
            await Reader.DisposeAsync();
        }

        private HashEntry[] CheckpointEntries()
        {
            (Guid Session, long Q, StreamId ResumeId) held;
            lock (_checkpointLock) held = _checkpoint;
            return
            [
                new("s", held.Session.ToString("N")),
                new("resumeId", held.ResumeId.ToString()),
                new("q", held.Q),
                new("complete", "1"),
                new("bytes", CheckpointText.Length),
                new("at", 1),
                new("json", CheckpointText),
            ];
        }

        private IConnectionMultiplexer Multiplexer()
        {
            var database = Substitute.For<IDatabase>();
            database.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(call =>
            {
                if ((string)call.Arg<RedisKey>()! != (string)ObservationKeys.Checkpoint(Instance)!)
                    return Task.FromResult(Array.Empty<HashEntry>());
                if (Volatile.Read(ref _checkpointRead) is not { } held) return Task.FromResult(CheckpointEntries());
                _checkpointReadReached.TrySetResult();
                return held.Task;
            });
            var batch = Substitute.For<IBatch>();
            batch.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(Array.Empty<HashEntry>()));
            batch.ExecuteAsync("TIME", Arg.Any<object[]>()).Returns(_ => Task.FromResult(RedisResult.Create(
                [RedisResult.Create(1_000L, ResultType.Integer), RedisResult.Create(0L, ResultType.Integer)])));
            database.CreateBatch(Arg.Any<object?>()).Returns(batch);
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
            return multiplexer;
        }

        private enum CursorMode
        {
            Readable,
            Fails,
            Missing,
        }

        private sealed class ScriptedReaders(Rig rig) : IObservationReaderViews
        {
            private Action? _beforeRound;
            private readonly SemaphoreSlim _polling = new(1, 1);
            private TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ObservationReaderView? Find(Guid instanceId) =>
                new(rig.Reader.Status, rig.Reader.CurrentSession, rig.Reader.LastQ, rig.Reader.Applied);

            public void RestoreInARoundAfterTheNextPoll(Action beforeRound) => Volatile.Write(ref _beforeRound, beforeRound);

            public Task ArmPollSignal()
            {
                _requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _requested.Task;
            }

            public async Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct)
            {
                Interlocked.Increment(ref rig._polls);
                _requested.TrySetResult();
                await _polling.WaitAsync(ct);
                try
                {
                    var request = await rig.Reader.PrepareAsync(rig.Cursor(), RedisTime, 1, 100, ct);
                    await ApplyAsync(request, ct);
                    if (Interlocked.Exchange(ref _beforeRound, null) is { } beforeRound)
                    {
                        beforeRound();
                        await ApplyAsync(await rig.Reader.PrepareAsync(rig.Cursor(), RedisTime, 1, 100, ct), ct);
                    }

                    return true;
                }
                finally
                {
                    _polling.Release();
                }
            }

            public async Task FoldWithoutPublishingAsync()
            {
                await _polling.WaitAsync().GuardedAsync("the fold to start");
                try
                {
                    await rig.Reader.PrepareAsync(rig.Cursor(), RedisTime, 1, 100, CancellationToken.None);
                }
                finally
                {
                    _polling.Release();
                }
            }

            public async Task<HeldRound> HoldRoundAsync()
            {
                await _polling.WaitAsync().GuardedAsync("the round to start");
                try
                {
                    var request = await rig.Reader.PrepareAsync(rig.Cursor(), RedisTime, 1, 100, CancellationToken.None);
                    return new HeldRound(async () =>
                    {
                        try
                        {
                            await ApplyAsync(request, CancellationToken.None);
                        }
                        finally
                        {
                            _polling.Release();
                        }
                    });
                }
                catch
                {
                    _polling.Release();
                    throw;
                }
            }

            private async Task ApplyAsync(ObservationReadRequest request, CancellationToken ct)
            {
                IReadOnlyList<ObservationStreamEntry> entries = request.SkipRead
                    ? []
                    : [.. rig.Script.After(request.After).Take(100)];
                await rig.Reader.ApplyReadAsync(entries, 100, ct);
            }
        }
    }

    private sealed class HeldRound(Func<Task> complete)
    {
        public Task CompleteAsync() => complete().GuardedAsync("the held round to publish");
    }

    private sealed class EntryScript
    {
        private readonly List<ObservationStreamEntry> _entries = [];

        public ObservationStreamEntry? Last => _entries.Count == 0 ? null : _entries[^1];

        public void Add(params ObservationStreamEntry[] entries) => _entries.AddRange(entries);

        public IEnumerable<ObservationStreamEntry> After(StreamId id) => _entries.Where(entry => entry.Id > id);
    }

    private sealed class GatedConsumer : IAdapterObservationConsumer
    {
        private readonly Channel<(Guid Session, long Q)> _started = Channel.CreateUnbounded<(Guid, long)>();
        private readonly Channel<(Guid Session, long Q)> _ended = Channel.CreateUnbounded<(Guid, long)>();
        private readonly List<(Guid Session, long Q)> _startedList = [];
        private readonly List<(Guid Session, long Q)> _finished = [];
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _lock = new();
        private (Guid Session, long FromQ, bool Fail)? _hold;
        private (Guid Session, long Q)? _failAt;

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "vendor.frame" };

        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public IReadOnlyList<(Guid Session, long Q)> Started
        {
            get { lock (_lock) return [.. _startedList]; }
        }

        public IReadOnlyList<(Guid Session, long Q)> Finished
        {
            get { lock (_lock) return [.. _finished]; }
        }

        public void Hold(Guid session, long fromQ, bool fail = false) => _hold = (session, fromQ, fail);

        public void FailAt(Guid session, long q) => _failAt = (session, q);

        public void Release() => _release.TrySetResult();

        public Task StartedAsync(Guid session, long q) => Read(_started, session, q, "the plugin to start applying a frame");

        public Task EndedAsync(Guid session, long q) => Read(_ended, session, q, "the plugin to end a frame");

        private static async Task Read(Channel<(Guid Session, long Q)> channel, Guid session, long q, string waitedFor)
        {
            while (await channel.Reader.ReadAsync().AsTask().GuardedAsync(waitedFor) != (session, q))
            {
            }
        }

        public async ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            try
            {
                await Apply(observation, ct);
            }
            finally
            {
                _ended.Writer.TryWrite((observation.SessionId, observation.Sequence));
            }
        }

        private async ValueTask Apply(AdapterObservation observation, CancellationToken ct)
        {
            var frame = (observation.SessionId, observation.Sequence);
            lock (_lock) _startedList.Add(frame);
            _started.Writer.TryWrite(frame);
            if (_hold is { } hold && hold.Session == observation.SessionId && observation.Sequence >= hold.FromQ)
            {
                await _release.Task.WaitAsync(ct);
                if (hold.Fail) throw new InvalidOperationException("The plugin cannot apply this frame.");
            }

            if (_failAt == frame) throw new InvalidOperationException("The plugin cannot apply this frame.");
            lock (_lock) _finished.Add(frame);
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
