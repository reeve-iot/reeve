using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorEvaluatorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly IReadOnlyDictionary<Guid, BabyMonitorVerdict> NoVerdicts = new Dictionary<Guid, BabyMonitorVerdict>();
    [Fact]
    public async Task Lost_commit_dispatches_nothing_and_confirmed_commit_dispatches_afterward()
    {
        var clock = Substitute.For<IBabyMonitorClock>(); clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
        var profiles = Substitute.For<IBabyMonitorProfileSource>(); profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, []));
        var sessions = Substitute.For<IBabyMonitorSessionStore>(); var states = Substitute.For<IBabyMonitorStateStore>();
        var stream = Substitute.For<IBabyMonitorStream>(); var motion = Substitute.For<IBabyMonitorMotionReader>(); var dispatch = Substitute.For<IBabyMonitorDispatcher>();
        var evaluator = new BabyMonitorEvaluator(clock, profiles, sessions, states, stream, motion, dispatch, Options.Create(new BabyMonitorOptions()), NullLogger<BabyMonitorEvaluator>.Instance, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        var camera = Guid.NewGuid(); var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Room", camera, new Dictionary<Guid,string>(), Rules(camera));
        var user = Guid.NewGuid(); var sid = Guid.NewGuid(); var sessionList = new BabyMonitorSessionList([new(sid,user,"phone")], []);
        var entry = new BabyMonitorSoundEntry("1000-0", Now, profile.CameraDeviceId!.Value, "crying", .8);
        stream.ReadAfterAsync(profile.Id, BabyMonitorStoredState.StreamOrigin, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([entry]);
        states.TryCommitAsync(profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorCommitOutcome.Lost);
        await evaluator.EvaluateProfileAsync(profile, sessionList, new(null, null), new Dictionary<Guid,BabyMonitorMotionReading>(), Now, NoVerdicts, CancellationToken.None);
        await dispatch.DidNotReceiveWithAnyArgs().DispatchAsync(default!, default!, default!, default);
        states.TryCommitAsync(profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorCommitOutcome.Committed);
        await evaluator.EvaluateProfileAsync(profile, sessionList, new(null, null), new Dictionary<Guid,BabyMonitorMotionReading>(), Now, NoVerdicts, CancellationToken.None);
        await dispatch.Received(1).DispatchAsync(profile, sessionList, Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(items => items.Count == 1 && items[0].Message.Kind == BabyMonitorMessageKinds.Alert), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatcher_delivers_when_recipient_access_check_times_out()
    {
        var user = Guid.NewGuid(); var camera = Guid.NewGuid();
        var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Nursery", camera, new Dictionary<Guid, string> { [user] = "Member" }, Rules(camera));
        var access = Substitute.For<IBabyMonitorUseAccess>();
        access.CheckAsync(user, camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(async call => { await Task.Delay(Timeout.Infinite, (CancellationToken)call[3]!); return BabyMonitorUseVerdict.Allowed; });
        var services = new ServiceCollection(); services.AddScoped(_ => access); await using var provider = services.BuildServiceProvider();
        var sender = Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>();
        var deliveryExpiredAtSend = true;
        _ = sender.SendAsync(user, Arg.Any<BabyMonitorMessage>(), Arg.Do<CancellationToken>(token => deliveryExpiredAtSend = token.IsCancellationRequested));
        var time = new FakeTimeProvider(Now);
        var dispatcher = new BabyMonitorDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), sender, Substitute.For<IBabyMonitorSessionStore>(), time, NullLogger<BabyMonitorDispatcher>.Instance);
        var sessions = new BabyMonitorSessionList([new(Guid.NewGuid(), user, "device")], []);
        using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(3), time);
        var dispatch = dispatcher.DispatchAsync(profile, sessions,
            [new(new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Alert, Now), BabyMonitorAudience.AllLive)], delivery.Token);
        time.Advance(BabyMonitorDispatcher.CheckTimeout);
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));
        await sender.Received(1).SendAsync(user, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>());
        deliveryExpiredAtSend.Should().BeFalse();
    }

    [Fact]
    public async Task Stale_sound_advances_cursor_without_opening_episode()
    {
        var clock = Substitute.For<IBabyMonitorClock>(); clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
        var profiles = Substitute.For<IBabyMonitorProfileSource>(); var sessions = Substitute.For<IBabyMonitorSessionStore>(); var states = Substitute.For<IBabyMonitorStateStore>();
        var stream = Substitute.For<IBabyMonitorStream>(); var motion = Substitute.For<IBabyMonitorMotionReader>(); var dispatch = Substitute.For<IBabyMonitorDispatcher>();
        var evaluator = new BabyMonitorEvaluator(clock, profiles, sessions, states, stream, motion, dispatch, Options.Create(new BabyMonitorOptions()), NullLogger<BabyMonitorEvaluator>.Instance, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        var camera = Guid.NewGuid(); var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Room", camera, new Dictionary<Guid,string>(), Rules(camera));
        var entry = new BabyMonitorSoundEntry("1000-0", Now.AddSeconds(-61), profile.CameraDeviceId!.Value, "crying", .8);
        stream.ReadAfterAsync(profile.Id, BabyMonitorStoredState.StreamOrigin, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([entry]);
        states.TryCommitAsync(profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { ((BabyMonitorStoredState)call[2]!).Machine.Episode.Should().BeNull(); ((BabyMonitorStoredState)call[2]!).Cursor.Should().Be("1000-0"); return BabyMonitorCommitOutcome.Committed; });
        await evaluator.EvaluateProfileAsync(profile, BabyMonitorSessionList.Empty, new(null, null), new Dictionary<Guid,BabyMonitorMotionReading>(), Now, NoVerdicts, CancellationToken.None);
    }

    [Fact]
    public async Task No_change_commit_still_refreshes_profile_liveness_time()
    {
        var f = new Fixture();
        var storedMachine = BabyMonitorEpisodeMachine.Run(null, f.Profile.Rules, [], Now.AddSeconds(-30), Guid.NewGuid()).State;
        var stored = new BabyMonitorStoredState(1, storedMachine, "0-0", [], Guid.NewGuid()) { LastCommittedAtUtc = Now.AddSeconds(-30) };
        f.States.TryCommitAsync(f.Profile.Id, "stored", Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ((BabyMonitorStoredState)call[2]!).LastCommittedAtUtc.Should().Be(Now);
                return BabyMonitorCommitOutcome.Committed;
            });
        await f.Evaluator().EvaluateProfileAsync(f.Profile, BabyMonitorSessionList.Empty, new("stored", stored), f.Readings, Now, NoVerdicts, CancellationToken.None);
    }

    [Fact]
    public async Task Lost_commit_warning_is_emitted_after_five_consecutive_profile_losses_and_a_commit_resets_the_count()
    {
        var f = new Fixture(); var logger = new WarningLogger<BabyMonitorEvaluator>();
        var outcomes = new Queue<BabyMonitorCommitOutcome>(new[] { 'L', 'L', 'L', 'L', 'C', 'L', 'L', 'L', 'L', 'L' }.Select(c => c == 'L' ? BabyMonitorCommitOutcome.Lost : BabyMonitorCommitOutcome.Committed));
        f.States.TryCommitAsync(f.Profile.Id, Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => outcomes.Dequeue());
        var evaluator = new BabyMonitorEvaluator(f.Clock, Substitute.For<IBabyMonitorProfileSource>(), Substitute.For<IBabyMonitorSessionStore>(),
            f.States, f.Stream, Substitute.For<IBabyMonitorMotionReader>(), f.Dispatch, Options.Create(new BabyMonitorOptions()), logger, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        foreach (var _ in Enumerable.Range(0, 9)) await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        logger.WarningMessages.Should().BeEmpty();
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        logger.WarningMessages.Should().ContainSingle(message => message.Contains("five consecutive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task False_exec_with_matching_readback_dispatches_once()
    {
        var f = new Fixture(); f.StreamEntries.Add(f.Sound("1000-0", Now));
        var states = new LandedWriteStateStore();
        var evaluator = new BabyMonitorEvaluator(f.Clock, Substitute.For<IBabyMonitorProfileSource>(), Substitute.For<IBabyMonitorSessionStore>(),
            states, f.Stream, Substitute.For<IBabyMonitorMotionReader>(), f.Dispatch, Options.Create(new BabyMonitorOptions()), NullLogger<BabyMonitorEvaluator>.Instance, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new("stale-raw", null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        states.ExecReturned.Should().BeFalse();
        states.StoredRaw.Should().Be(BabyMonitorStateJson.Serialize(states.LastWrite!));
        await f.Dispatch.Received(1).DispatchAsync(f.Profile, f.Sessions, Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(items => items.Count == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Commit_that_lands_before_stop_is_dispatched_with_independent_live_token()
    {
        var f = new Fixture();
        f.StreamEntries.Add(f.Sound("1000-0", Now));
        using var stop = new CancellationTokenSource();
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stop.Cancel();
                return BabyMonitorCommitOutcome.Committed;
            });
        var dispatchToken = default(CancellationToken);
        f.Dispatch.DispatchAsync(f.Profile, f.Sessions, Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(), Arg.Do<CancellationToken>(token => dispatchToken = token))
            .Returns(Task.CompletedTask);

        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, stop.Token);

        stop.IsCancellationRequested.Should().BeTrue();
        dispatchToken.Should().NotBe(stop.Token);
        dispatchToken.IsCancellationRequested.Should().BeFalse();
        await f.Dispatch.Received(1).DispatchAsync(f.Profile, f.Sessions,
            Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(items => items.Count == 1 && items[0].Message.Kind == BabyMonitorMessageKinds.Alert),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_token_is_cancelled_when_the_delivery_budget_runs_out_and_not_before()
    {
        var f = new Fixture(); f.StreamEntries.Add(f.Sound("1000-0", Now)); var time = new FakeTimeProvider(Now);
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        var dispatched = new TaskCompletionSource<CancellationToken>(); var release = new TaskCompletionSource();
        f.Dispatch.DispatchAsync(f.Profile, f.Sessions, Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(), Arg.Any<CancellationToken>())
            .Returns(call => { dispatched.SetResult((CancellationToken)call[3]!); return release.Task; });

        var evaluation = f.Evaluator(time: time).EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        var token = await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(BabyMonitorEvaluator.DeliveryBudget - TimeSpan.FromMilliseconds(100));
        var cancelledEarly = token.IsCancellationRequested;
        time.Advance(TimeSpan.FromMilliseconds(100));
        var cancelledOnTime = token.IsCancellationRequested;
        release.SetResult();
        await evaluation.WaitAsync(TimeSpan.FromSeconds(10));

        (cancelledEarly, cancelledOnTime).Should().Be((false, true));
    }

    [Theory]
    [InlineData("sessions")]
    [InlineData("motion")]
    public async Task Stop_during_the_preparation_pass_ends_the_tick_without_a_failure_warning_or_marking_alive(string stoppedIn)
    {
        var f = new Fixture(); var logger = new WarningLogger<BabyMonitorEvaluator>(); using var stop = new CancellationTokenSource();
        var profile = f.Profile with { Rules = f.Profile.Rules with { MotionEnabled = true } };
        var profiles = Substitute.For<IBabyMonitorProfileSource>(); profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [profile]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>(); var motion = Substitute.For<IBabyMonitorMotionReader>();
        sessions.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(_ => Stopping(stoppedIn == "sessions", f.Sessions));
        motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Stopping<IReadOnlyDictionary<Guid, BabyMonitorMotionReading>>(stoppedIn == "motion", f.Readings));
        f.States.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead(null, null));

        var tick = () => f.Evaluator(profiles, sessions, motion, logger: logger).RunTickAsync(stop.Token);

        await tick.Should().ThrowAsync<OperationCanceledException>();
        await f.States.DidNotReceiveWithAnyArgs().MarkAliveAsync(default, default);
        logger.WarningMessages.Should().BeEmpty();

        Task<T> Stopping<T>(bool here, T value)
        {
            if (!here) return Task.FromResult(value);
            stop.Cancel();
            return Task.FromCanceled<T>(stop.Token);
        }
    }

    [Fact]
    public async Task Landed_commit_reaches_every_recipient_when_stop_is_already_requested_even_if_a_check_fails()
    {
        var f = new Fixture(); f.StreamEntries.Add(f.Sound("1000-0", Now));
        var users = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var sessions = new BabyMonitorSessionList(users.Select(u => new BabyMonitorSessionRecord(Guid.NewGuid(), u, "phone")).ToArray(), []);
        var access = Substitute.For<IBabyMonitorUseAccess>();
        access.CheckAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            ((CancellationToken)call[3]!).ThrowIfCancellationRequested();
            return (Guid)call[0]! == users[1] ? throw new InvalidOperationException("database unavailable") : Task.FromResult(BabyMonitorUseVerdict.Allowed);
        });
        var delivered = new List<Guid>(); var sender = Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>();
        sender.SendAsync(Arg.Any<Guid>(), Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            ((CancellationToken)call[2]!).ThrowIfCancellationRequested(); delivered.Add((Guid)call[0]!); return Task.CompletedTask;
        });
        var services = new ServiceCollection(); services.AddScoped(_ => access); await using var provider = services.BuildServiceProvider();
        var dispatcher = new BabyMonitorDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), sender, Substitute.For<IBabyMonitorSessionStore>(), TimeProvider.System, NullLogger<BabyMonitorDispatcher>.Instance);
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        using var stop = new CancellationTokenSource(); stop.Cancel();

        await f.Evaluator(dispatcher: dispatcher).EvaluateProfileAsync(f.Profile, sessions, new(null, null), f.Readings, Now, NoVerdicts, stop.Token);

        delivered.Should().BeEquivalentTo(users);
    }

    [Fact]
    public async Task A_dispatch_that_throws_after_a_landed_commit_is_logged_and_does_not_escape()
    {
        var f = new Fixture(); f.StreamEntries.Add(f.Sound("1000-0", Now)); var logger = new WarningLogger<BabyMonitorEvaluator>();
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        f.Dispatch.DispatchAsync(f.Profile, f.Sessions, Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new OperationCanceledException()));
        var evaluator = new BabyMonitorEvaluator(f.Clock, Substitute.For<IBabyMonitorProfileSource>(), Substitute.For<IBabyMonitorSessionStore>(),
            f.States, f.Stream, Substitute.For<IBabyMonitorMotionReader>(), f.Dispatch, Options.Create(new BabyMonitorOptions()), logger, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        using var stop = new CancellationTokenSource(); stop.Cancel();

        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, stop.Token);

        logger.WarningMessages.Should().ContainSingle(message => message.Contains("dispatch failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Dispatched_messages_carry_the_fields_the_contract_lists_for_their_kind()
    {
        var f = new Fixture(); var mum = Guid.NewGuid(); var profile = f.Profile with { Members = new Dictionary<Guid, string> { [mum] = "Mum" } };
        f.StreamEntries.Add(f.Sound("1000-0", Now));
        f.States.TryCommitAsync(profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        IReadOnlyList<BabyMonitorOutgoing>? sent = null;
        f.Dispatch.DispatchAsync(profile, f.Sessions, Arg.Do<IReadOnlyList<BabyMonitorOutgoing>>(items => sent = items), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        var alert = sent!.Single().Message;
        alert.Kind.Should().Be(BabyMonitorMessageKinds.Alert);
        alert.ProfileName.Should().Be("Room");
        alert.Trigger.Should().Be(BabyMonitorTriggers.Sound);
        alert.SoundClass.Should().Be("crying");
        alert.RingCount.Should().Be(1);
        alert.EpisodeId.Should().NotBeNull();

        var open = BabyMonitorEpisodeMachine.Run(null, profile.Rules, [new BabyMonitorSoundInput(Now, f.Camera, "crying", .8)], Now, Guid.NewGuid()).State;
        var stored = new BabyMonitorStoredState(1, open, "1000-0", [], Guid.NewGuid());
        f.StreamEntries.Clear(); f.StreamEntries.Add(new BabyMonitorAcknowledgeEntry("1001-0", Now.AddSeconds(1), open.Episode!.Id, mum));
        f.States.TryCommitAsync(profile.Id, "raw", Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new("raw", stored), f.Readings, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);
        var acknowledged = sent!.Single(item => item.Message.Kind == BabyMonitorMessageKinds.Acknowledged).Message;
        acknowledged.SubjectUserId.Should().Be(mum);
        acknowledged.SubjectDisplayName.Should().Be("Mum");
        acknowledged.EpisodeId.Should().Be(open.Episode.Id);
    }

    [Fact]
    public async Task Failed_access_check_is_cached_so_a_later_message_does_not_pay_for_it_again()
    {
        var user = Guid.NewGuid(); var camera = Guid.NewGuid();
        var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Nursery", camera, new Dictionary<Guid, string> { [user] = "Member" }, Rules(camera));
        var access = Substitute.For<IBabyMonitorUseAccess>();
        access.CheckAsync(user, camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns<Task<BabyMonitorUseVerdict>>(_ => throw new InvalidOperationException("database unavailable"));
        var services = new ServiceCollection(); services.AddScoped(_ => access); await using var provider = services.BuildServiceProvider();
        var sender = Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>();
        var dispatcher = new BabyMonitorDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), sender, Substitute.For<IBabyMonitorSessionStore>(), TimeProvider.System, NullLogger<BabyMonitorDispatcher>.Instance);
        var sessions = new BabyMonitorSessionList([new(Guid.NewGuid(), user, "device")], []);
        await dispatcher.DispatchAsync(profile, sessions,
        [
            new(new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Alert, Now), BabyMonitorAudience.AllLive),
            new(new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Ended, Now), BabyMonitorAudience.AllLive)
        ], CancellationToken.None);
        await access.Received(1).CheckAsync(user, camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await sender.Received(2).SendAsync(user, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stream_read_resumes_from_stored_cursor_and_does_not_count_a_reread_sound_twice()
    {
        var f = new Fixture();
        var profile = f.Profile with { Rules = f.Profile.Rules with { SoundCount = 2, SoundWindow = TimeSpan.FromSeconds(10) } };
        var first = new BabyMonitorSoundEntry("900-0", Now, f.Camera, "crying", .8);
        var state = new MemoryEpisodeStore(new(1, BabyMonitorEpisodeMachine.Run(null, profile.Rules, [], Now, Guid.NewGuid()).State, "0-0", [], Guid.NewGuid()));
        var stream = new CursorSoundStream(first);
        f.States.TryCommitAsync(profile.Id, Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { state.Save((BabyMonitorStoredState)call[2]!); return Task.FromResult(BabyMonitorCommitOutcome.Committed); });
        var evaluator = new BabyMonitorEvaluator(f.Clock, Substitute.For<IBabyMonitorProfileSource>(), Substitute.For<IBabyMonitorSessionStore>(),
            f.States, stream, Substitute.For<IBabyMonitorMotionReader>(), f.Dispatch, Options.Create(new BabyMonitorOptions()), NullLogger<BabyMonitorEvaluator>.Instance, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        await evaluator.EvaluateProfileAsync(profile, f.Sessions, state.Read(), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await evaluator.EvaluateProfileAsync(profile, f.Sessions, state.Read(), f.Readings, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);
        stream.Cursors.Should().Equal("0-0", "900-0");
        state.State!.Machine.RecentDetections.Should().ContainSingle();
        state.State.Machine.Episode.Should().BeNull();
        await f.Dispatch.DidNotReceiveWithAnyArgs().DispatchAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Motion_reader_sample_reaches_machine_and_dispatches_motion_alert()
    {
        var f = new Fixture();
        var profile = f.Profile with { Rules = f.Profile.Rules with { MotionEnabled = true, MotionMinDuration = TimeSpan.Zero } };
        var readings = new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, true) };
        f.States.TryCommitAsync(profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { ((BabyMonitorStoredState)call[2]!).Machine.Episode!.Trigger.Should().Be(BabyMonitorTrigger.Motion); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new(null, null), readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.Received(1).DispatchAsync(profile, f.Sessions,
            Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(items => items.Any(item => item.Message.Kind == BabyMonitorMessageKinds.Alert && item.Message.Trigger == BabyMonitorTriggers.Motion)),
            Arg.Any<CancellationToken>());

        var calm = new Fixture();
        var calmProfile = calm.Profile with { Rules = calm.Profile.Rules with { MotionEnabled = true, MotionMinDuration = TimeSpan.Zero } };
        calm.States.TryCommitAsync(calmProfile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { ((BabyMonitorStoredState)call[2]!).Machine.Episode.Should().BeNull(); return BabyMonitorCommitOutcome.Committed; });
        await calm.Evaluator().EvaluateProfileAsync(calmProfile, calm.Sessions, new(null, null), new Dictionary<Guid, BabyMonitorMotionReading> { [calm.Camera] = new(true, false) }, Now, NoVerdicts, CancellationToken.None);
    }

    [Fact]
    public async Task Counted_motion_on_an_unavailable_camera_dispatches_a_motion_alert()
    {
        var f = new Fixture();
        var profile = f.Profile with { Rules = f.Profile.Rules with { MotionEnabled = true, MotionMinDuration = TimeSpan.Zero } };
        var readings = new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, true) };
        f.States.TryCommitAsync(profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new(null, null), readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.Received(1).DispatchAsync(profile, f.Sessions,
            Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(items => items.Any(item => item.Message.Kind == BabyMonitorMessageKinds.Alert && item.Message.Trigger == BabyMonitorTriggers.Motion)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pass_three_failure_does_not_block_later_profiles_or_mark_alive()
    {
        var f = new Fixture(); var later = Guid.NewGuid();
        var profiles = Substitute.For<IBabyMonitorProfileSource>();
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [f.Profile, f.Profile with { Id = later }]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>();
        sessions.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionList([new(Guid.NewGuid(), f.User, "phone")], []));
        var state = Substitute.For<IBabyMonitorStateStore>();
        state.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => new BabyMonitorStateRead(null, null));
        var stream = Substitute.For<IBabyMonitorStream>();
        stream.ReadAfterAsync(f.Profile.Id, Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<BabyMonitorStreamEntry>>>(_ => throw new InvalidOperationException("stream failure"));
        var motion = Substitute.For<IBabyMonitorMotionReader>(); motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, BabyMonitorMotionReading>());
        var evaluator = new BabyMonitorEvaluator(f.Clock, profiles, sessions, state, stream, motion, f.Dispatch, Options.Create(new BabyMonitorOptions()), NullLogger<BabyMonitorEvaluator>.Instance, TimeProvider.System, new BabyMonitorPictureBoard(TimeProvider.System));
        await evaluator.RunTickAsync(CancellationToken.None);
        await state.Received(1).TryCommitAsync(later, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await state.Received(1).MarkAliveAsync(Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Owner_handover_uses_stored_episode_and_timestamps()
    {
        var f = new Fixture();
        var state = BabyMonitorEpisodeMachine.Run(null, f.Profile.Rules, [new BabyMonitorSoundInput(Now, f.Camera, "crying", .8)], Now, Guid.NewGuid()).State;
        var stored = new BabyMonitorStoredState(1, state, "900-0", [], Guid.NewGuid());
        var later = Now.AddMinutes(5);
        f.StreamEntries.Add(f.Sound("301000-0", later.AddSeconds(-30)));
        f.States.ReadAsync(f.Profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead("raw", stored));
        f.States.TryCommitAsync(f.Profile.Id, "raw", Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new("raw", stored), f.Readings, later, NoVerdicts, CancellationToken.None);
        await f.Stream.Received(1).ReadAfterAsync(f.Profile.Id, "900-0", Arg.Any<int>(), Arg.Any<CancellationToken>());
        await f.Dispatch.Received(1).DispatchAsync(f.Profile, f.Sessions, Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(o => o.Any(x => x.Message.RingCount == 2)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stream_acknowledge_and_test_commands_are_cursor_committed_once()
    {
        var f = new Fixture(); var eid = Guid.NewGuid();
        f.StreamEntries.Add(new BabyMonitorAcknowledgeEntry("1000-0", Now, eid, f.User));
        f.StreamEntries.Add(new BabyMonitorTestEntry("1001-0", Now, f.SessionId, f.User));
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.Received(1).DispatchAsync(f.Profile, f.Sessions, Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(o => o.Any(m => m.Message.Kind == BabyMonitorMessageKinds.Test)), Arg.Any<CancellationToken>());
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.Stream.Received(2).ReadAfterAsync(f.Profile.Id, Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Newer_profile_version_reaches_machine_reconfiguration()
    {
        var f = new Fixture();
        var changed = f.Profile with { Rules = f.Profile.Rules with { ProfileVersion = 2 } };
        var opened = BabyMonitorEpisodeMachine.Run(null, f.Profile.Rules, [new BabyMonitorSoundInput(Now, f.Camera, "crying", .8)], Now, Guid.NewGuid()).State;
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { ((BabyMonitorStoredState)call[2]!).Machine.ProfileVersion.Should().Be(2); ((BabyMonitorStoredState)call[2]!).Machine.Episode.Should().NotBeNull(); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator().EvaluateProfileAsync(changed, f.Sessions, new("raw", new(1, opened, "0-0", [], Guid.NewGuid())), f.Readings, Now, NoVerdicts, CancellationToken.None);
    }

    [Fact]
    public async Task Stale_profile_snapshot_is_skipped_without_rewriting_newer_state()
    {
        var f = new Fixture(); var logger = new WarningLogger<BabyMonitorEvaluator>(); var evaluator = f.Evaluator(logger: logger);
        var read = NewerStoredState(f, Now.AddSeconds(-1));
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, read, f.Readings, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, read, f.Readings, Now.AddSeconds(2), NoVerdicts, CancellationToken.None);
        await f.States.DidNotReceive().TryCommitAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await f.Stream.DidNotReceive().ReadAfterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        logger.WarningMessages.Should().ContainSingle(message => message.Contains("newer version"));
    }

    [Fact]
    public async Task Stale_profile_snapshot_is_evaluated_once_the_newer_commit_is_older_than_twice_the_refresh()
    {
        var f = new Fixture();
        f.States.TryCommitAsync(f.Profile.Id, "newer-raw", Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, NewerStoredState(f, Now.AddSeconds(-11)), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.States.Received(1).TryCommitAsync(f.Profile.Id, "newer-raw", Arg.Is<BabyMonitorStoredState>(next => next.Machine.ProfileVersion == 1),
            Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    private static BabyMonitorStateRead NewerStoredState(Fixture f, DateTimeOffset committedAt)
    {
        var storedMachine = BabyMonitorEpisodeMachine.Run(null, f.Profile.Rules with { ProfileVersion = 2 },
            [new BabyMonitorSoundInput(Now, f.Camera, "crying", .8)], Now, Guid.NewGuid()).State;
        return new("newer-raw", new BabyMonitorStoredState(1, storedMachine, "1-0", [], Guid.NewGuid()) { LastCommittedAtUtc = committedAt });
    }

    [Fact]
    public async Task Dispatched_reminder_carries_only_the_fields_the_contract_lists()
    {
        var f = new Fixture(); var profile = f.Profile with { Rules = f.Profile.Rules with { QuietPeriod = TimeSpan.FromMinutes(20), ReminderInterval = TimeSpan.FromMinutes(3) } };
        var open = BabyMonitorEpisodeMachine.Run(null, profile.Rules, [new BabyMonitorSoundInput(Now, f.Camera, "crying", .8)], Now, Guid.NewGuid()).State;
        var acknowledged = BabyMonitorEpisodeMachine.Run(open, profile.Rules, [new BabyMonitorAcknowledgeInput(Now.AddMinutes(1), open.Episode!.Id, f.User)], Now.AddMinutes(1), Guid.NewGuid()).State;
        f.StreamEntries.Add(f.Sound("2000-0", Now.AddMinutes(3).AddSeconds(30)));
        f.States.TryCommitAsync(profile.Id, "raw", Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        IReadOnlyList<BabyMonitorOutgoing>? sent = null;
        f.Dispatch.DispatchAsync(profile, f.Sessions, Arg.Do<IReadOnlyList<BabyMonitorOutgoing>>(items => sent = items), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new("raw", new BabyMonitorStoredState(1, acknowledged, "1000-0", [], Guid.NewGuid())),
            f.Readings, Now.AddMinutes(4), NoVerdicts, CancellationToken.None);
        var reminder = sent!.Single().Message;
        reminder.Kind.Should().Be(BabyMonitorMessageKinds.Reminder);
        reminder.EpisodeId.Should().Be(open.Episode.Id);
        reminder.RingCount.Should().Be(2);
        reminder.ProfileName.Should().BeNull();
        reminder.Trigger.Should().BeNull();
        reminder.SoundClass.Should().BeNull();
        reminder.SubjectUserId.Should().BeNull();
    }

    [Fact]
    public async Task Stop_during_a_commit_dispatches_that_profile_and_ends_the_tick_before_the_next_profile_commits()
    {
        var f = new Fixture(); var second = f.Profile with { Id = Guid.NewGuid() };
        var profiles = Substitute.For<IBabyMonitorProfileSource>(); profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [f.Profile, second]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>(); sessions.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(f.Sessions);
        f.States.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead(null, null));
        f.Stream.ReadAfterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            ((CancellationToken)call[3]!).ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<BabyMonitorStreamEntry>>([f.Sound("1000-0", Now)]);
        });
        using var stop = new CancellationTokenSource();
        f.States.TryCommitAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { stop.Cancel(); return BabyMonitorCommitOutcome.Committed; });

        var tick = () => f.Evaluator(profiles, sessions).RunTickAsync(stop.Token);

        await tick.Should().ThrowAsync<OperationCanceledException>();
        await f.Dispatch.Received(1).DispatchAsync(f.Profile, f.Sessions, Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(), Arg.Any<CancellationToken>());
        await f.States.DidNotReceive().TryCommitAsync(second.Id, Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await f.States.DidNotReceiveWithAnyArgs().MarkAliveAsync(default, default);
    }

    [Fact]
    public async Task Lost_commit_retries_later_and_dispatches_only_after_commit()
    {
        var f=new Fixture(); f.StreamEntries.Add(f.Sound("1-0",Now));
        f.States.TryCommitAsync(f.Profile.Id,null,Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>()).Returns(BabyMonitorCommitOutcome.Lost,BabyMonitorCommitOutcome.Committed);
        var evaluator=f.Evaluator();
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null,null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.DidNotReceiveWithAnyArgs().DispatchAsync(default!,default!,default!,default);
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null,null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.Received(1).DispatchAsync(f.Profile,f.Sessions,Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(),Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Evaluator_advances_cursor_to_last_read_entry()
    {
        var f=new Fixture(); f.StreamEntries.Add(f.Sound("1-0",Now)); f.StreamEntries.Add(f.Sound("2-0",Now.AddSeconds(1)));
        f.States.TryCommitAsync(f.Profile.Id,null,Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>())
            .Returns(call=> { ((BabyMonitorStoredState)call[2]!).Cursor.Should().Be("2-0"); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null,null), f.Readings, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);
    }

    [Fact]
    public async Task Open_episode_is_evaluated_without_sessions_and_can_end()
    {
        var f=new Fixture(); var old=Now.AddMinutes(-4);
        var opened=BabyMonitorEpisodeMachine.Run(null,f.Profile.Rules,[new BabyMonitorSoundInput(old,f.Camera,"crying",.8)],old,Guid.NewGuid()).State;
        var stored=new BabyMonitorStoredState(1,opened,"0-0",[],Guid.NewGuid());
        f.States.TryCommitAsync(f.Profile.Id,"raw",Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>())
            .Returns(call=> { ((BabyMonitorStoredState)call[2]!).Machine.Episode.Should().BeNull(); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator().EvaluateProfileAsync(f.Profile, BabyMonitorSessionList.Empty, new("raw",stored), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.Received(1).DispatchAsync(f.Profile,BabyMonitorSessionList.Empty,Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(o=>o.Any(x=>x.Message.Kind==BabyMonitorMessageKinds.Ended)),Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stale_input_is_not_dispatched_but_its_id_is_saved()
    {
        var f=new Fixture(); f.StreamEntries.Add(f.Sound("1-0",Now.AddSeconds(-61)));
        f.States.TryCommitAsync(f.Profile.Id,null,Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>())
            .Returns(call=> { var next=(BabyMonitorStoredState)call[2]!; next.Cursor.Should().Be("1-0"); next.Machine.Episode.Should().BeNull(); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null,null), f.Readings, Now, NoVerdicts, CancellationToken.None);
        await f.Dispatch.DidNotReceiveWithAnyArgs().DispatchAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Idle_profile_is_deleted_and_not_committed()
    {
        var f=new Fixture(); var profiles=Substitute.For<IBabyMonitorProfileSource>(); profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorHousehold(true,[f.Profile])));
        var sessions=Substitute.For<IBabyMonitorSessionStore>(); sessions.ListAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(BabyMonitorSessionList.Empty);
        f.States.ReadAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorStateRead(null,null)));
        f.States.TryDeleteIdleAsync(f.Profile.Id,null,Arg.Any<CancellationToken>()).Returns(true);
        var evaluator=f.Evaluator(profiles,sessions);
        await evaluator.RunTickAsync(CancellationToken.None);
        await f.States.Received(1).TryDeleteIdleAsync(f.Profile.Id,null,Arg.Any<CancellationToken>());
        await f.States.DidNotReceive().TryCommitAsync(Arg.Any<Guid>(),Arg.Any<string?>(),Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Idle_delete_is_not_attempted_while_an_episode_is_open()
    {
        var f = new Fixture();
        var opened = BabyMonitorEpisodeMachine.Run(null, f.Profile.Rules,
            [new BabyMonitorSoundInput(Now.AddMinutes(-4), f.Camera, "crying", .8)], Now.AddMinutes(-4), Guid.NewGuid()).State;
        var stored = new BabyMonitorStoredState(1, opened, "0-0", [], Guid.NewGuid());
        var profiles = Substitute.For<IBabyMonitorProfileSource>();
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [f.Profile]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>();
        sessions.ListAsync(f.Profile.Id, Arg.Any<CancellationToken>()).Returns(BabyMonitorSessionList.Empty);
        f.States.ReadAsync(f.Profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead("raw", stored));
        f.States.TryCommitAsync(f.Profile.Id, "raw", Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { ((BabyMonitorStoredState)call[2]!).Machine.Episode.Should().BeNull(); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator(profiles, sessions).RunTickAsync(CancellationToken.None);
        await f.States.DidNotReceive().TryDeleteIdleAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await f.Dispatch.Received(1).DispatchAsync(f.Profile, BabyMonitorSessionList.Empty,
            Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(items => items.Any(item => item.Message.Kind == BabyMonitorMessageKinds.Ended)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Disabled_tick_does_not_mark_evaluator_alive()
    {
        var f = new Fixture();
        var profiles = Substitute.For<IBabyMonitorProfileSource>();
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(false, []));
        await f.Evaluator(profiles).RunTickAsync(CancellationToken.None);
        await f.States.DidNotReceive().MarkAliveAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Profile_failure_does_not_stop_other_profiles_or_the_next_tick()
    {
        var f=new Fixture(); var other=f.Profile with { Id=Guid.NewGuid() };
        var profiles=Substitute.For<IBabyMonitorProfileSource>(); profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorHousehold(true,[f.Profile,other])));
        var sessions=Substitute.For<IBabyMonitorSessionStore>(); var failed=true;
        sessions.ListAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(_=> failed ? throw new InvalidOperationException("first profile") : Task.FromResult(BabyMonitorSessionList.Empty));
        sessions.ListAsync(other.Id,Arg.Any<CancellationToken>()).Returns(BabyMonitorSessionList.Empty);
        f.States.ReadAsync(other.Id,Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorStateRead(null,null)));
        var evaluator=f.Evaluator(profiles,sessions); await evaluator.RunTickAsync(CancellationToken.None);
        await f.States.Received(1).TryDeleteIdleAsync(other.Id,Arg.Any<string?>(),Arg.Any<CancellationToken>());
        failed=false; f.Clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now.AddSeconds(6));
        f.States.ReadAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorStateRead(null,null)));
        await evaluator.RunTickAsync(CancellationToken.None);
        await f.States.Received(1).TryDeleteIdleAsync(f.Profile.Id,Arg.Any<string?>(),Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Profile_refresh_failure_is_backed_off_and_skips_motion_reads()
    {
        var f = new Fixture(); var profiles = Substitute.For<IBabyMonitorProfileSource>(); var calls = 0;
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(new BabyMonitorHousehold(true, [f.Profile]));
            return Task.FromException<BabyMonitorHousehold>(new InvalidOperationException("database unavailable"));
        });
        var sessions = Substitute.For<IBabyMonitorSessionStore>();
        sessions.ListAsync(f.Profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionList([new(Guid.NewGuid(), f.User, "phone")], []));
        f.States.ReadAsync(f.Profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead(null, null));
        var motion = Substitute.For<IBabyMonitorMotionReader>();
        motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, BabyMonitorMotionReading>());
        var evaluator = f.Evaluator(profiles, sessions, motion);
        await evaluator.RunTickAsync(CancellationToken.None);
        f.Clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now.AddSeconds(6));
        await evaluator.RunTickAsync(CancellationToken.None);
        f.Clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now.AddSeconds(7));
        await evaluator.RunTickAsync(CancellationToken.None);
        calls.Should().Be(2);
        await motion.Received(1).ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Corrupt_state_is_treated_as_fresh_and_replaced_by_commit()
    {
        var f=new Fixture(); f.StreamEntries.Add(f.Sound("1-0",Now));
        f.States.ReadAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorStateRead("{broken",null)));
        f.States.TryCommitAsync(f.Profile.Id,"{broken",Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>())
            .Returns(call=> { ((BabyMonitorStoredState)call[2]!).Machine.Episode.Should().NotBeNull(); return BabyMonitorCommitOutcome.Committed; });
        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new("{broken",null), f.Readings, Now, NoVerdicts, CancellationToken.None);
    }

    [Fact]
    public async Task Motion_read_failure_keeps_sound_evaluation_available()
    {
        var f=new Fixture(); var profiles=Substitute.For<IBabyMonitorProfileSource>(); profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorHousehold(true,[f.Profile with { Rules=f.Profile.Rules with { MotionEnabled=true } }])));
        var sessions=Substitute.For<IBabyMonitorSessionStore>(); sessions.ListAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(Task.FromResult(f.Sessions));
        f.StreamEntries.Add(f.Sound("1-0",Now)); f.States.ReadAsync(f.Profile.Id,Arg.Any<CancellationToken>()).Returns(Task.FromResult(new BabyMonitorStateRead(null,null)));
        f.States.TryCommitAsync(f.Profile.Id,null,Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>()).Returns(BabyMonitorCommitOutcome.Committed);
        var motion=Substitute.For<IBabyMonitorMotionReader>(); motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyDictionary<Guid,BabyMonitorMotionReading>>>(_=>throw new InvalidOperationException("motion unavailable"));
        var evaluator=f.Evaluator(profiles,sessions,motion); await evaluator.RunTickAsync(CancellationToken.None);
        await f.Dispatch.Received(1).DispatchAsync(Arg.Is<BabyMonitorProfileSnapshot>(p=>p.Id==f.Profile.Id),f.Sessions,Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(o=>o.Any(x=>x.Message.Kind==BabyMonitorMessageKinds.Alert)),Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Competing_evaluators_dispatch_only_the_commit_winner()
    {
        var f=new Fixture(); f.StreamEntries.Add(f.Sound("1-0",Now)); var hasCommitted=false;
        f.States.TryCommitAsync(f.Profile.Id,null,Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>())
            .Returns(_=> { if(hasCommitted) return BabyMonitorCommitOutcome.Lost; hasCommitted=true; return BabyMonitorCommitOutcome.Committed; });
        await Task.WhenAll(f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null,null), f.Readings, Now, NoVerdicts, CancellationToken.None),
            f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null,null), f.Readings, Now, NoVerdicts, CancellationToken.None));
        await f.Dispatch.Received(1).DispatchAsync(f.Profile,f.Sessions,Arg.Is<IReadOnlyList<BabyMonitorOutgoing>>(o=>o.Count==1),Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Persisted_cursor_prevents_reapplying_ack_after_evaluator_restart()
    {
        var f=new Fixture(); var episode=BabyMonitorEpisodeMachine.Run(null,f.Profile.Rules,[new BabyMonitorSoundInput(Now,f.Camera,"crying",.8)],Now,Guid.NewGuid()).State;
        var ack=new BabyMonitorAcknowledgeEntry("1000-0",Now.AddSeconds(1),episode.Episode!.Id,f.User); var db=new MemoryEpisodeStore(new(1,episode,"0-0",[],Guid.NewGuid()));
        var stream=new SingleAckStream(ack); var first=f.WithPersistence(db,stream).Evaluator();
        await first.EvaluateProfileAsync(f.Profile, f.Sessions, db.Read(), f.Readings, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);
        db.State!.Machine.Episode!.IsAcknowledged.Should().BeTrue();
        var second=f.WithPersistence(db,stream).Evaluator();
        await second.EvaluateProfileAsync(f.Profile, f.Sessions, db.Read(), f.Readings, Now.AddSeconds(2), NoVerdicts, CancellationToken.None);
        db.State.Machine.Episode!.AcknowledgedAt.Should().Be(ack.At);
        stream.ReadAfterCalls.Should().Be(2);
    }

    [Fact]
    public async Task Dispatcher_sends_and_warns_when_recipient_access_check_throws()
    {
        var user=Guid.NewGuid(); var camera=Guid.NewGuid(); var profile=new BabyMonitorProfileSnapshot(Guid.NewGuid(),"Nursery",camera,new Dictionary<Guid,string>{{user,"Member"}},Rules(camera));
        var access=Substitute.For<IBabyMonitorUseAccess>();
        access.CheckAsync(user,camera,Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>()).Returns<Task<BabyMonitorUseVerdict>>(_=>throw new InvalidOperationException("database unavailable"));
        var services=new ServiceCollection(); services.AddScoped(_=>access); await using var provider=services.BuildServiceProvider();
        var sender=Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>(); var logger=new WarningLogger<BabyMonitorDispatcher>();
        var dispatcher=new BabyMonitorDispatcher(provider.GetRequiredService<IServiceScopeFactory>(),sender, Substitute.For<IBabyMonitorSessionStore>(), TimeProvider.System, logger);
        var sessions=new BabyMonitorSessionList([new(Guid.NewGuid(),user,"device")],[]);
        await dispatcher.DispatchAsync(profile,sessions,[new(new BabyMonitorMessage(profile.Id,BabyMonitorMessageKinds.Alert,Now),BabyMonitorAudience.AllLive)],CancellationToken.None);
        await sender.Received(1).SendAsync(user,Arg.Any<BabyMonitorMessage>(),Arg.Any<CancellationToken>());
        logger.WarningMessages.Should().ContainSingle(message=>message.Contains("access check failed",StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Removed_camera_profile_changed_end_bypasses_current_camera_access_check()
    {
        var user = Guid.NewGuid();
        var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Nursery", null, new Dictionary<Guid, string> { [user] = "Member" }, Rules(Guid.NewGuid()));
        var access = Substitute.For<IBabyMonitorUseAccess>();
        access.CheckAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorUseVerdict.CameraNotViewable);
        var services = new ServiceCollection(); services.AddScoped(_ => access); await using var provider = services.BuildServiceProvider();
        var sender = Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>();
        var dispatcher = new BabyMonitorDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), sender, Substitute.For<IBabyMonitorSessionStore>(), TimeProvider.System, NullLogger<BabyMonitorDispatcher>.Instance);
        var sessions = new BabyMonitorSessionList([new(Guid.NewGuid(), user, "device")], []);
        await dispatcher.DispatchAsync(profile, sessions,
            [new(new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Ended, Now) { EpisodeId = Guid.NewGuid(), Reason = BabyMonitorReasons.ProfileChanged }, BabyMonitorAudience.AllLive)],
            CancellationToken.None);
        await sender.Received(1).SendAsync(user, Arg.Is<BabyMonitorMessage>(message => message.Reason == BabyMonitorReasons.ProfileChanged), Arg.Any<CancellationToken>());
        await access.DidNotReceiveWithAnyArgs().CheckAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_test_entry_is_sent_to_its_session_owner_up_to_the_stale_input_age_and_dropped_after_it()
    {
        var f = new Fixture(); var fresh = Guid.NewGuid(); var atLimit = Guid.NewGuid(); var stale = Guid.NewGuid();
        f.StreamEntries.Add(new BabyMonitorTestEntry("1000-0", Now.AddSeconds(-61), stale, f.User));
        f.StreamEntries.Add(new BabyMonitorTestEntry("2000-0", Now.AddSeconds(-60), atLimit, f.User));
        f.StreamEntries.Add(new BabyMonitorTestEntry("3000-0", Now, fresh, f.User));
        f.CaptureCommit();

        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);

        var tests = f.Sent.Where(o => o.Message.Kind == BabyMonitorMessageKinds.Test).ToArray();
        tests.Select(o => o.SessionId).Should().BeEquivalentTo<Guid?>([atLimit, fresh]);
        tests.Should().NotBeEmpty().And.OnlyContain(o => o.Audience == BabyMonitorAudience.SessionOwner && o.UserId == f.User && o.Message.SessionId == o.SessionId);
        f.Committed!.Recent.Should().BeEmpty();
    }

    [Fact]
    public async Task Recent_events_record_session_starts_but_not_test_alerts_or_lapsed_sessions()
    {
        var f = new Fixture(); var started = Guid.NewGuid();
        f.StreamEntries.Add(new BabyMonitorSessionStartedEntry("1000-0", Now.AddSeconds(-2), Guid.NewGuid(), started));
        f.StreamEntries.Add(new BabyMonitorTestEntry("1001-0", Now.AddSeconds(-1), f.SessionId, f.User));
        var sessions = new BabyMonitorSessionList(f.Sessions.Live, [new(Guid.NewGuid(), Guid.NewGuid(), "other")]);
        f.CaptureCommit();

        await f.Evaluator().EvaluateProfileAsync(f.Profile, sessions, new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);

        f.Committed!.Recent.Select(e => (e.Kind, e.UserId)).Should().Equal((BabyMonitorRecentEventKinds.SessionStarted, started));
        f.Sent.Should().ContainSingle().Which.Message.Kind.Should().Be(BabyMonitorMessageKinds.Test);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lapsed_session_sends_nothing_records_nothing_and_loses_its_index_field_whether_or_not_the_phone_came_back(bool phoneCameBack)
    {
        var f = new Fixture();
        var lapsed = phoneCameBack ? new BabyMonitorSessionRecord(Guid.NewGuid(), f.User, "phone") : new BabyMonitorSessionRecord(Guid.NewGuid(), Guid.NewGuid(), "gone");
        f.CaptureCommit();

        await f.Evaluator().EvaluateProfileAsync(f.Profile, new(f.Sessions.Live, [lapsed]), new(null, null), f.Readings, Now, NoVerdicts, CancellationToken.None);

        f.Sent.Should().BeEmpty();
        f.Committed!.Recent.Should().BeEmpty();
        f.CommittedLapsed.Should().Equal(lapsed.SessionId);
    }

    [Fact]
    public async Task Camera_fault_is_committed_to_state_without_dispatching_a_message()
    {
        var f = new Fixture(); f.CaptureCommit(); var evaluator = f.Evaluator();
        var readings = new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) };
        for (var second = 0; second <= 60; second++)
            await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, f.Committed), readings, Now.AddSeconds(second), NoVerdicts, CancellationToken.None);
        f.Committed!.Health!.Reasons().Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
        f.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_camera_reading_never_raises_health()
    {
        var f = new Fixture(); f.CaptureCommit(); var evaluator = f.Evaluator();
        var none = new Dictionary<Guid, BabyMonitorMotionReading>();
        for (var second = 0; second <= 61; second++)
            await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, f.Committed), none, Now.AddSeconds(second), NoVerdicts, CancellationToken.None);
        f.Committed!.Health!.Reasons().Should().BeEmpty();
        f.Committed.Health.Availability.FailingSince.Should().BeNull();
    }

    [Fact]
    public async Task A_profile_whose_camera_became_null_ends_its_open_episode_as_profile_changed_and_resets_the_camera_health()
    {
        var f = new Fixture(); f.CaptureCommit(); var evaluator = f.Evaluator();
        var open = new BabyMonitorEpisode(Guid.NewGuid(), Now.AddMinutes(-1), BabyMonitorTrigger.Sound, "crying", Now.AddSeconds(-5), Now.AddSeconds(-5), 1, null, null);
        var stored = StoredWith(f, RaisedHealth(f.Camera)) with { Machine = BabyMonitorMachineState.Initial(f.Profile.Rules) with { Episode = open } };
        var retired = f.Profile with { CameraDeviceId = null, Rules = f.Profile.Rules with { CameraDeviceId = null } };

        await evaluator.EvaluateProfileAsync(retired, f.Sessions, new(null, stored), new Dictionary<Guid, BabyMonitorMotionReading>(), Now.AddSeconds(61), NoVerdicts, CancellationToken.None);

        f.Sent.Should().ContainSingle(item => item.Message.Kind == BabyMonitorMessageKinds.Ended && item.Message.Reason == BabyMonitorReasons.ProfileChanged);
        f.Committed!.Machine.Episode.Should().BeNull();
        f.Committed.Health!.Reasons().Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_with_no_camera_and_a_live_session_has_no_picture_target()
    {
        var f = new Fixture(); var retired = f.Profile with { CameraDeviceId = null, Rules = f.Profile.Rules with { CameraDeviceId = null } };
        var rig = new TickRig(f, retired);
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = new(Guid.NewGuid(), "old-route") } };

        await rig.TickAsync(0);

        f.Board.Targets().Should().BeEmpty("a retired camera is not probed with the route it had");
    }

    [Fact]
    public async Task Missing_camera_reading_does_not_clear_a_raised_reason()
    {
        var f = new Fixture(); f.CaptureCommit(); var evaluator = f.Evaluator();
        var stored = StoredWith(f, RaisedHealth(f.Camera));
        var none = new Dictionary<Guid, BabyMonitorMotionReading>();
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, stored), none, Now.AddSeconds(61), NoVerdicts, CancellationToken.None);
        for (var second = 62; second <= 100; second++)
            await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, f.Committed), none, Now.AddSeconds(second), NoVerdicts, CancellationToken.None);
        f.Committed!.Health!.Reasons().Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
    }

    [Fact]
    public async Task Operator_stopped_camera_clears_a_raised_reason_without_dispatch()
    {
        var f = new Fixture(); f.CaptureCommit(); var evaluator = f.Evaluator();
        var stored = StoredWith(f, RaisedHealth(f.Camera));
        var stopped = new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) { OperatorStopped = true } };
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, stored), stopped, Now.AddSeconds(61), NoVerdicts, CancellationToken.None);
        f.Committed!.Health!.Reasons().Should().BeEmpty();
        f.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Operator_stopped_camera_that_reads_unavailable_never_raises_where_the_same_reading_would()
    {
        var stoppedFixture = new Fixture(); stoppedFixture.CaptureCommit(); var stoppedEvaluator = stoppedFixture.Evaluator();
        var stopped = new Dictionary<Guid, BabyMonitorMotionReading> { [stoppedFixture.Camera] = new(false, null) { OperatorStopped = true } };
        for (var second = 0; second <= 120; second++)
        {
            await stoppedEvaluator.EvaluateProfileAsync(stoppedFixture.Profile, stoppedFixture.Sessions, new(null, stoppedFixture.Committed), stopped, Now.AddSeconds(second), NoVerdicts, CancellationToken.None);
            stoppedFixture.Committed!.Health!.Reasons().Should().BeEmpty();
        }
        stoppedFixture.Sent.Should().BeEmpty();

        var running = new Fixture(); running.CaptureCommit(); var runningEvaluator = running.Evaluator();
        var unavailable = new Dictionary<Guid, BabyMonitorMotionReading> { [running.Camera] = new(false, null) };
        for (var second = 0; second <= 60; second++)
            await runningEvaluator.EvaluateProfileAsync(running.Profile, running.Sessions, new(null, running.Committed), unavailable, Now.AddSeconds(second), NoVerdicts, CancellationToken.None);
        running.Committed!.Health!.Reasons().Should().ContainSingle();
    }

    [Fact]
    public async Task Lost_health_commit_is_retried_on_the_next_accepted_tick()
    {
        var f = new Fixture();
        var prior = BabyMonitorHealthState.Initial(f.Camera) with
        {
            Availability = new BabyMonitorSignalState(false, Now.AddSeconds(-60), null, Now.AddSeconds(-1))
        };
        var stored = new BabyMonitorStoredState(1, BabyMonitorMachineState.Initial(f.Profile.Rules), "0-0", [], Guid.NewGuid()) { Health = prior };
        var attempt = 0;
        var candidates = new List<BabyMonitorStoredState>();
        f.States.TryCommitAsync(f.Profile.Id, null, Arg.Do<BabyMonitorStoredState>(next => candidates.Add(next)), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempt == 1 ? BabyMonitorCommitOutcome.Lost : BabyMonitorCommitOutcome.Committed);
        var evaluator = f.Evaluator();
        var readings = new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) };
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, stored), readings, Now, NoVerdicts, CancellationToken.None);
        candidates.Should().ContainSingle().Which.Health!.Reasons().Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
        await evaluator.EvaluateProfileAsync(f.Profile, f.Sessions, new(null, stored), readings, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);
        candidates.Should().HaveCount(2);
        candidates[1].Health!.Reasons().Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
        f.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Live_session_reads_camera_and_raises_even_when_motion_is_disabled()
    {
        var f = new Fixture(); f.CaptureCommit();
        var profiles = Substitute.For<IBabyMonitorProfileSource>();
        var profile = f.Profile with { Rules = f.Profile.Rules with { MotionEnabled = false } };
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [profile]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>();
        sessions.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(f.Sessions);
        f.States.ReadAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(_ => new BabyMonitorStateRead(null, f.Committed));
        var motion = Substitute.For<IBabyMonitorMotionReader>();
        motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) });
        var evaluator = f.Evaluator(profiles, sessions, motion);

        for (var second = 0; second <= 60; second++)
        {
            f.Clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now.AddSeconds(second));
            await evaluator.RunTickAsync(CancellationToken.None);
        }

        await motion.Received().ReadAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(f.Camera)), Arg.Any<CancellationToken>());
        f.Committed!.Health!.Reasons().Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
    }

    [Fact]
    public async Task Owner_handover_keeps_a_failing_run_when_the_next_read_is_inside_the_gap()
    {
        var f = new Fixture(); f.CaptureCommit();
        var health = BabyMonitorHealthState.Initial(f.Camera) with
        {
            Availability = new BabyMonitorSignalState(false, Now.AddSeconds(-55), null, Now)
        };
        var stored = new BabyMonitorStoredState(1, BabyMonitorMachineState.Initial(f.Profile.Rules), "0-0", [], Guid.NewGuid()) { Health = health };

        await f.Evaluator().EvaluateProfileAsync(f.Profile, f.Sessions, new(null, stored),
            new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) }, Now.AddSeconds(5), NoVerdicts, CancellationToken.None);

        f.Committed!.Health!.Reasons().Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
    }

    [Fact]
    public async Task Losing_the_last_session_resets_health_without_dispatch()
    {
        var f = new Fixture(); f.CaptureCommit();
        var health = BabyMonitorHealthState.Initial(f.Camera) with
        {
            Availability = new BabyMonitorSignalState(true, Now.AddMinutes(-2), null, Now)
        };
        var stored = new BabyMonitorStoredState(1, BabyMonitorMachineState.Initial(f.Profile.Rules), "0-0", [], Guid.NewGuid()) { Health = health };

        await f.Evaluator().EvaluateProfileAsync(f.Profile, BabyMonitorSessionList.Empty, new(null, stored),
            new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) }, Now.AddSeconds(1), NoVerdicts, CancellationToken.None);

        f.Committed!.Health!.Reasons().Should().BeEmpty();
        f.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_picture_verdict_every_thirty_seconds_raises_no_picture_once_at_sixty_seconds_and_is_consumed_by_one_tick_only()
    {
        var f = new Fixture(); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };

        await rig.TickAsync(-1);
        for (var second = 0; second <= 60; second++)
        {
            if (second % 30 == 0) f.Board.Record(f.Camera, route, BabyMonitorVerdict.Failing);
            await rig.TickAsync(second);
            var health = rig.Stored[f.Profile.Id].Health!;
            health.Reasons().Should().Equal(second < 60 ? Array.Empty<string>() : new[] { BabyMonitorReasons.NoPicture }, $"tick {second}");
            health.Picture.LastObservedAt.Should().Be(Now.AddSeconds(second / 30 * 30), $"tick {second}: a verdict is observed by the tick that takes it, once");
        }
        f.Sent.Should().BeEmpty();
        rig.Logger.Informations.Count(message => message.Contains("raised")).Should().Be(1);
    }

    [Fact]
    public async Task Two_profiles_on_one_camera_take_the_same_verdict_in_the_same_tick()
    {
        var f = new Fixture(); var second = f.Profile with { Id = Guid.NewGuid(), Name = "Second" };
        var rig = new TickRig(f, f.Profile, second);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };

        await rig.TickAsync(-1);
        for (var tick = 0; tick <= 60; tick += 30)
        {
            f.Board.Record(f.Camera, route, BabyMonitorVerdict.Failing);
            await rig.TickAsync(tick);
        }

        rig.Stored[f.Profile.Id].Health!.Reasons().Should().Equal(BabyMonitorReasons.NoPicture);
        rig.Stored[second.Id].Health!.Reasons().Should().Equal(BabyMonitorReasons.NoPicture);
    }

    [Fact]
    public async Task Targets_are_only_the_cameras_of_live_session_profiles_that_are_not_operator_stopped_each_with_its_route()
    {
        var f = new Fixture();
        BabyMonitorProfileSnapshot Make(Guid cam) => f.Profile with { Id = Guid.NewGuid(), CameraDeviceId = cam, Rules = f.Profile.Rules with { CameraDeviceId = cam, MotionEnabled = true } };
        Guid live = Guid.NewGuid(), noSession = Guid.NewGuid(), stopped = Guid.NewGuid(), noSource = Guid.NewGuid();
        var (pLive, pNone, pStopped, pNoSource) = (Make(live), Make(noSession), Make(stopped), Make(noSource));
        var rig = new TickRig(f, pLive, pNone, pStopped, pNoSource);
        rig.Lists[pNone.Id] = new BabyMonitorSessionList([], [new(Guid.NewGuid(), f.User, "phone")]);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>
        {
            [live] = new(true, null) { Route = route }, [noSession] = new(true, null) { Route = new(Guid.NewGuid(), "x") },
            [stopped] = new(false, null) { OperatorStopped = true }, [noSource] = new(false, null)
        };

        await rig.TickAsync(0);

        f.Board.Targets().Should().BeEquivalentTo(new Dictionary<Guid, BabyMonitorPictureTarget>
        {
            [live] = new(route, null), [noSource] = new(null, null)
        });
    }

    [Fact]
    public async Task A_tick_whose_commit_is_lost_still_consumes_the_picture_verdict_and_the_run_continues_on_the_next_one()
    {
        var f = new Fixture(); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(-1);
        var picture = new BabyMonitorSignalState(false, Now.AddSeconds(-30), null, Now.AddSeconds(-30));
        rig.Stored[f.Profile.Id] = StoredWith(f, BabyMonitorHealthState.Initial(f.Camera) with { Picture = picture });
        rig.Outcomes.Enqueue(BabyMonitorCommitOutcome.Lost);

        f.Board.Record(f.Camera, route, BabyMonitorVerdict.Failing);
        await rig.TickAsync(0);
        await rig.TickAsync(1);
        rig.Stored[f.Profile.Id].Health!.Picture.Should().Be(picture, "the lost tick took the verdict, so tick 1 saw none");
        for (var second = 2; second < 30; second++) await rig.TickAsync(second);
        rig.Stored[f.Profile.Id].Health!.Reasons().Should().BeEmpty();

        f.Board.Record(f.Camera, route, BabyMonitorVerdict.Failing);
        await rig.TickAsync(30);

        rig.Stored[f.Profile.Id].Health!.Reasons().Should().Equal(BabyMonitorReasons.NoPicture);
        rig.Logger.Informations.Count(message => message.Contains("raised")).Should().Be(1);
    }

    [Fact]
    public async Task Every_tick_replaces_the_target_set_and_a_switched_off_monitor_and_an_idle_one_leave_it_empty()
    {
        var f = new Fixture(); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        void Leave() { f.Board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?> { [Guid.NewGuid()] = route }, []); f.Board.Targets().Should().NotBeEmpty(); }

        rig.Household = new BabyMonitorHousehold(false, []);
        Leave(); await rig.TickAsync(0);
        f.Board.Targets().Should().BeEmpty();

        rig.Household = new BabyMonitorHousehold(true, [f.Profile]);
        rig.Lists[f.Profile.Id] = BabyMonitorSessionList.Empty;
        Leave(); await rig.TickAsync(10);
        f.Board.Targets().Should().BeEmpty();
    }

    [Fact]
    public async Task A_camera_with_no_reading_this_tick_keeps_its_route_and_a_reading_with_no_source_clears_it()
    {
        var f = new Fixture(); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(0);

        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>();
        await rig.TickAsync(1);
        f.Board.Targets()[f.Camera].Route.Should().Be(route);

        rig.Readings = () => throw new InvalidOperationException("read failed");
        await rig.TickAsync(2);
        f.Board.Targets()[f.Camera].Route.Should().Be(route);

        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) };
        await rig.TickAsync(3);
        f.Board.Targets()[f.Camera].Route.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_that_was_operator_stopped_and_is_not_any_more_is_passed_as_re_enabled_once()
    {
        var time = new FakeTimeProvider(); var f = new Fixture(time); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(0);
        f.Board.Targets()[f.Camera].WarmupFrom.Should().BeNull("the first sight of a camera is the run's own warm-up, not a re-enable");

        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) { OperatorStopped = true } };
        await rig.TickAsync(1);
        f.Board.Targets().Should().BeEmpty();

        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(2);
        var stamp = f.Board.Targets()[f.Camera].WarmupFrom;
        stamp.Should().NotBeNull();

        time.Advance(TimeSpan.FromSeconds(20));
        await rig.TickAsync(3);
        f.Board.Targets()[f.Camera].WarmupFrom.Should().Be(stamp);
    }

    [Fact]
    public async Task Starting_a_run_forgets_the_routes_and_stopped_cameras_of_the_one_before()
    {
        var f = new Fixture(); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(0);
        rig.Evaluator.ResetRun();
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>();
        await rig.TickAsync(1);
        f.Board.Targets()[f.Camera].Route.Should().BeNull("the earlier run's route is not reused");

        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(false, null) { OperatorStopped = true } };
        await rig.TickAsync(2);
        rig.Evaluator.ResetRun();
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>();
        await rig.TickAsync(3);
        f.Board.Targets().Should().ContainKey(f.Camera, "a stop seen in the earlier run is not remembered");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(4);
        f.Board.Targets()[f.Camera].WarmupFrom.Should().BeNull("a camera stopped in an earlier run is not a re-enable in this one");
    }

    [Fact]
    public async Task A_camera_that_no_profile_names_any_more_loses_its_route_and_its_stopped_mark()
    {
        var f = new Fixture(); var rig = new TickRig(f, f.Profile);
        var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading> { [f.Camera] = new(true, null) { Route = route } };
        await rig.TickAsync(0);
        var other = f.Profile with { Id = Guid.NewGuid(), CameraDeviceId = Guid.NewGuid() };
        rig.Household = new BabyMonitorHousehold(true, [other]);
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>();
        await rig.TickAsync(10);

        rig.Household = new BabyMonitorHousehold(true, [f.Profile]);
        rig.Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>();
        await rig.TickAsync(20);

        f.Board.Targets()[f.Camera].Route.Should().BeNull("the route belonged to a camera nothing monitored in between");
    }

    private sealed class TickRig
    {
        public readonly Fixture F;
        public readonly BabyMonitorTestLogger<BabyMonitorEvaluator> Logger = new();
        public readonly Dictionary<Guid, BabyMonitorStoredState> Stored = [];
        public readonly Dictionary<Guid, BabyMonitorSessionList> Lists = [];
        public readonly Queue<BabyMonitorCommitOutcome> Outcomes = new();
        public BabyMonitorHousehold Household;
        public Func<IReadOnlyDictionary<Guid, BabyMonitorMotionReading>> Readings = () => new Dictionary<Guid, BabyMonitorMotionReading>();
        public readonly BabyMonitorEvaluator Evaluator;

        public TickRig(Fixture f, params BabyMonitorProfileSnapshot[] profiles)
        {
            F = f; Household = new BabyMonitorHousehold(true, profiles);
            var source = Substitute.For<IBabyMonitorProfileSource>(); source.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => Household);
            var sessions = Substitute.For<IBabyMonitorSessionStore>(); sessions.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => Lists.GetValueOrDefault((Guid)call[0]!, f.Sessions));
            f.States.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => new BabyMonitorStateRead(null, Stored.GetValueOrDefault((Guid)call[0]!)));
            f.States.TryCommitAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (Outcomes.TryDequeue(out var outcome) && outcome != BabyMonitorCommitOutcome.Committed) return Task.FromResult(outcome);
                    Stored[(Guid)call[0]!] = (BabyMonitorStoredState)call[2]!;
                    return Task.FromResult(BabyMonitorCommitOutcome.Committed);
                });
            f.Stream.ReadAfterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<BabyMonitorStreamEntry>>([]));
            var motion = Substitute.For<IBabyMonitorMotionReader>();
            motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Readings()));
            Evaluator = f.Evaluator(source, sessions, motion, logger: Logger);
        }

        public Task TickAsync(int second)
        {
            F.Clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now.AddSeconds(second));
            return Evaluator.RunTickAsync(CancellationToken.None);
        }
    }

    private static BabyMonitorHealthState RaisedHealth(Guid camera)
    {
        var timings = new BabyMonitorHealthTimings(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(75));
        BabyMonitorHealthState? state = null;
        for (var second = 0; second <= 60; second++)
            state = BabyMonitorHealthMachine.Run(state, camera, new(true, false, BabyMonitorVerdict.Failing, null), timings, Now.AddSeconds(second)).State;
        state!.Reasons().Should().ContainSingle();
        return state;
    }

    private static BabyMonitorStoredState StoredWith(Fixture f, BabyMonitorHealthState health)
        => new(1, BabyMonitorMachineState.Initial(f.Profile.Rules), "0-0", [], Guid.NewGuid()) { Health = health };

    [Fact]
    public async Task A_message_is_stamped_with_the_commit_time_of_the_state_that_produced_it()
    {
        var f = new Fixture(); var mum = Guid.NewGuid(); var profile = f.Profile with { Members = new Dictionary<Guid, string> { [mum] = "Mum" } };
        var commits = new List<BabyMonitorStoredState>();
        var sent = new List<(int CommitsSoFar, BabyMonitorOutgoing Item)>();
        f.States.TryCommitAsync(profile.Id, Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => { commits.Add((BabyMonitorStoredState)call[2]!); return Task.FromResult(BabyMonitorCommitOutcome.Committed); });
        f.Dispatch.When(d => d.DispatchAsync(Arg.Any<BabyMonitorProfileSnapshot>(), Arg.Any<BabyMonitorSessionList>(), Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(), Arg.Any<CancellationToken>()))
            .Do(call => sent.AddRange(((IReadOnlyList<BabyMonitorOutgoing>)call[2]!).Select(item => (commits.Count, item))));
        var first = Now; var second = Now.AddMinutes(1);

        f.StreamEntries.Add(f.Sound("1000-0", first));
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new(null, null), f.Readings, first, NoVerdicts, CancellationToken.None);
        var opened = commits.Single();
        f.StreamEntries.Clear(); f.StreamEntries.Add(new BabyMonitorAcknowledgeEntry("1001-0", second, opened.Machine.Episode!.Id, mum));
        await f.Evaluator().EvaluateProfileAsync(profile, f.Sessions, new("raw", opened), f.Readings, second, NoVerdicts, CancellationToken.None);

        commits.Should().HaveCount(2);
        commits[1].LastCommittedAtUtc.Should().BeAfter(commits[0].LastCommittedAtUtc!.Value);
        sent.Select(entry => entry.Item.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Alert, BabyMonitorMessageKinds.Acknowledged);
        foreach (var (commitsSoFar, item) in sent) item.Message.SentAtUtc.Should().Be(commits[commitsSoFar - 1].LastCommittedAtUtc);
    }

    private sealed class Fixture
    {
        public readonly Guid Camera = Guid.NewGuid(), User = Guid.NewGuid(), SessionId = Guid.NewGuid();
        public readonly IBabyMonitorClock Clock = Substitute.For<IBabyMonitorClock>();
        public readonly BabyMonitorProfileSnapshot Profile;
        public readonly BabyMonitorSessionList Sessions;
        public readonly IReadOnlyDictionary<Guid,BabyMonitorMotionReading> Readings = new Dictionary<Guid,BabyMonitorMotionReading>();
        public readonly IBabyMonitorStateStore States = Substitute.For<IBabyMonitorStateStore>();
        public readonly IBabyMonitorStream Stream = Substitute.For<IBabyMonitorStream>();
        public readonly IBabyMonitorDispatcher Dispatch = Substitute.For<IBabyMonitorDispatcher>();
        public readonly BabyMonitorPictureBoard Board;
        public readonly List<BabyMonitorStreamEntry> StreamEntries = [];
        public readonly List<BabyMonitorOutgoing> Sent = [];
        public BabyMonitorStoredState? Committed { get; private set; }
        public IReadOnlyCollection<Guid> CommittedLapsed { get; private set; } = [];
        public Fixture(TimeProvider? boardTime = null)
        {
            Board = new(boardTime ?? TimeProvider.System);
            Clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
            Profile = new(Guid.NewGuid(), "Room", Camera, new Dictionary<Guid,string>(), Rules(Camera));
            Sessions = new([new(SessionId, User, "phone")], []);
            Stream.ReadAfterAsync(Profile.Id, Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ => StreamEntries.ToArray());
        }
        public void CaptureCommit()
        {
            States.TryCommitAsync(Profile.Id, null, Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(call => { Committed = (BabyMonitorStoredState)call[2]!; CommittedLapsed = (IReadOnlyCollection<Guid>)call[4]!; return Task.FromResult(BabyMonitorCommitOutcome.Committed); });
            Dispatch.When(d => d.DispatchAsync(Arg.Any<BabyMonitorProfileSnapshot>(), Arg.Any<BabyMonitorSessionList>(), Arg.Any<IReadOnlyList<BabyMonitorOutgoing>>(), Arg.Any<CancellationToken>()))
                .Do(call => Sent.AddRange((IReadOnlyList<BabyMonitorOutgoing>)call[2]!));
        }
        public BabyMonitorSoundEntry Sound(string id, DateTimeOffset at) => new(id, at, Camera, "crying", .8);
        public Fixture WithPersistence(MemoryEpisodeStore store, SingleAckStream stream)
        {
            States.ReadAsync(Profile.Id,Arg.Any<CancellationToken>()).Returns(_=>store.Read());
            States.TryCommitAsync(Profile.Id,Arg.Any<string?>(),Arg.Any<BabyMonitorStoredState>(),Arg.Any<TimeSpan>(),Arg.Any<IReadOnlyCollection<Guid>>(),Arg.Any<CancellationToken>())
                .Returns(call=> { store.Save((BabyMonitorStoredState)call[2]!); return Task.FromResult(BabyMonitorCommitOutcome.Committed); });
            Stream.ReadAfterAsync(Profile.Id,Arg.Any<string>(),Arg.Any<int>(),Arg.Any<CancellationToken>()).Returns(call=>stream.Read((string)call[1]!));
            return this;
        }
        public BabyMonitorEvaluator Evaluator(IBabyMonitorProfileSource? profiles=null, IBabyMonitorSessionStore? sessions=null, IBabyMonitorMotionReader? motion=null, IBabyMonitorDispatcher? dispatcher=null, ILogger<BabyMonitorEvaluator>? logger=null, TimeProvider? time=null)
        {
            return new(Clock, profiles ?? Substitute.For<IBabyMonitorProfileSource>(), sessions ?? Substitute.For<IBabyMonitorSessionStore>(), States, Stream, motion ?? Substitute.For<IBabyMonitorMotionReader>(), dispatcher ?? Dispatch, Options.Create(new BabyMonitorOptions()), logger ?? NullLogger<BabyMonitorEvaluator>.Instance, time ?? TimeProvider.System, Board);
        }
    }
    private sealed class MemoryEpisodeStore(BabyMonitorStoredState state)
    {
        public BabyMonitorStoredState? State { get; private set; }=state;
        public BabyMonitorStateRead Read()=>new("persisted",State);
        public void Save(BabyMonitorStoredState next)=>State=next;
    }
    private sealed class LandedWriteStateStore : IBabyMonitorStateStore
    {
        public bool ExecReturned { get; private set; }
        public string? StoredRaw { get; private set; }
        public BabyMonitorStoredState? LastWrite { get; private set; }
        public Task<BabyMonitorStateRead> ReadAsync(Guid profileId, CancellationToken ct) => Task.FromResult(new BabyMonitorStateRead(StoredRaw, LastWrite));
        public Task<BabyMonitorCommitOutcome> TryCommitAsync(Guid profileId, string? expectedRaw, BabyMonitorStoredState next, TimeSpan ttl, IReadOnlyCollection<Guid> lapsedSessionIds, CancellationToken ct)
        {
            LastWrite = next;
            StoredRaw = BabyMonitorStateJson.Serialize(next);
            ExecReturned = false;
            return Task.FromResult(StoredRaw == BabyMonitorStateJson.Serialize(next) ? BabyMonitorCommitOutcome.Committed : BabyMonitorCommitOutcome.Lost);
        }
        public Task<bool> TryDeleteIdleAsync(Guid profileId, string? expectedRaw, CancellationToken ct) => Task.FromResult(false);
        public Task MarkAliveAsync(DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class CursorSoundStream(BabyMonitorStreamEntry entry) : IBabyMonitorStream
    {
        public List<string> Cursors { get; } = [];
        public Task<IReadOnlyList<BabyMonitorStreamEntry>> ReadAfterAsync(Guid profileId, string cursor, int count, CancellationToken ct)
        { Cursors.Add(cursor); return Task.FromResult<IReadOnlyList<BabyMonitorStreamEntry>>(StringComparer.Ordinal.Compare(entry.Id, cursor) > 0 ? [entry] : []); }
        public Task AppendSoundAsync(IReadOnlyCollection<Guid> profileIds, Guid cameraDeviceId, string soundClass, double? confidence, CancellationToken ct) => throw new NotSupportedException();
        public Task AppendAcknowledgeAsync(Guid profileId, Guid episodeId, Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task AppendTestAsync(Guid profileId, Guid sessionId, Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task AppendSessionStartedAsync(Guid profileId, Guid sessionId, Guid userId, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class SingleAckStream(BabyMonitorAcknowledgeEntry entry)
    {
        public int ReadAfterCalls { get; private set; }
        public IReadOnlyList<BabyMonitorStreamEntry> Read(string cursor) { ReadAfterCalls++; return cursor.CompareTo(entry.Id,StringComparison.Ordinal)<0 ? [entry] : []; }
    }
    private sealed class WarningLogger<T> : ILogger<T>
    {
        public List<string> WarningMessages { get; }=[];
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
        public bool IsEnabled(LogLevel logLevel)=>true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter)
        { if(level==LogLevel.Warning) WarningMessages.Add(formatter(state,error)); }
    }
    private static BabyMonitorRules Rules(Guid camera) => new(Guid.NewGuid(), 1, camera, new HashSet<string>(["crying"], StringComparer.OrdinalIgnoreCase), 1, TimeSpan.Zero, .5, false, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3), null);
}
