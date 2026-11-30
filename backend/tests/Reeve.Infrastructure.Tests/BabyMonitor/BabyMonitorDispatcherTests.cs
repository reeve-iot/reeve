using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorDispatcherTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private readonly Guid _camera = Guid.NewGuid(), _first = Guid.NewGuid(), _second = Guid.NewGuid(), _profileId = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly IBabyMonitorUseAccess _access = Substitute.For<IBabyMonitorUseAccess, IAsyncDisposable>();
    private readonly IBabyMonitorMessageSender _sender = Substitute.For<IBabyMonitorMessageSender>();
    private readonly IBabyMonitorSessionStore _sessionStore = Substitute.For<IBabyMonitorSessionStore>();
    private readonly CapturingLogger _logger = new();
    private readonly CancellationTokenSource _delivery = new();
    private readonly ServiceProvider _provider;
    private int _scopes, _disposals;

    public BabyMonitorDispatcherTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => { _scopes++; return _access; });
        _provider = services.BuildServiceProvider();
        _access.CheckAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorUseVerdict.Allowed);
        ((IAsyncDisposable)_access).DisposeAsync().Returns(_ => { _disposals++; return ValueTask.CompletedTask; });
        _sessionStore.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorSessionList.Empty);
    }

    public async ValueTask DisposeAsync() { _delivery.Dispose(); await _provider.DisposeAsync(); }

    [Fact]
    public async Task A_sender_that_ignores_its_token_and_spends_the_budget_ends_the_dispatch_and_abandons_the_rest_with_one_warning()
    {
        _sender.SendAsync(_first, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ => { _delivery.Cancel(); return new TaskCompletionSource().Task; });

        await Dispatch(Alert(), Health()).WaitAsync(Guard);

        await _sender.ReceivedWithAnyArgs(1).SendAsync(default, default!, default);
        await _access.ReceivedWithAnyArgs(1).CheckAsync(default, default(Guid?), default!, default);
        _logger.Warnings.Should().ContainSingle(message => message.Contains("abandoned"));
        _logger.Warnings.Should().NotContain(message => message.Contains("delivery failed"));
    }

    [Fact]
    public async Task A_budget_already_spent_checks_nobody_and_sends_nothing_not_even_an_unchecked_end()
    {
        _delivery.Cancel();

        await Dispatch(Alert(), Ended()).WaitAsync(Guard);

        await _sender.DidNotReceiveWithAnyArgs().SendAsync(default, default!, default);
        await _access.DidNotReceiveWithAnyArgs().CheckAsync(default, default(Guid?), default!, default);
        _logger.Warnings.Should().ContainSingle(message => message.Contains("abandoned"));
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("hangs")]
    [InlineData("answers allowed")]
    public async Task An_access_check_overtaken_by_the_delivery_budget_never_delivers(string how)
    {
        _access.CheckAsync(_first, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _delivery.Cancel();
            if (how == "throws") ((CancellationToken)call[3]!).ThrowIfCancellationRequested();
            return how == "hangs" ? new TaskCompletionSource<BabyMonitorUseVerdict>().Task : Task.FromResult(BabyMonitorUseVerdict.Allowed);
        });

        await Dispatch(Alert()).WaitAsync(Guard);

        await _sender.DidNotReceiveWithAnyArgs().SendAsync(default, default!, default);
        _logger.Warnings.Should().ContainSingle(message => message.Contains("abandoned"));
        _logger.Warnings.Should().NotContain(message => message.Contains("access check failed"));
    }

    [Fact]
    public async Task An_access_check_that_ignores_its_token_is_cut_at_its_sub_budget_delivers_and_keeps_its_scope_until_it_ends()
    {
        var hung = new TaskCompletionSource<BabyMonitorUseVerdict>();
        _access.CheckAsync(_first, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(hung.Task);

        var dispatch = Dispatch(Alert());
        _time.Advance(BabyMonitorDispatcher.CheckTimeout);
        await dispatch.WaitAsync(Guard);

        await _sender.Received(1).SendAsync(_first, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>());
        await _sender.Received(1).SendAsync(_second, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>());
        _logger.Warnings.Should().ContainSingle(message => message.Contains("access check failed"));
        (_scopes, _disposals).Should().Be((1, 0));
        hung.SetResult(BabyMonitorUseVerdict.Allowed);
        await WaitUntil(() => _disposals == 1);
    }

    [Fact]
    public async Task A_check_cut_at_its_own_timeout_delivers_every_remaining_recipient_unchecked_within_the_budget()
    {
        var users = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        _access.CheckAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource<BabyMonitorUseVerdict>().Task);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);

        var dispatch = DispatchTo(users, budget.Token, Alert());
        _time.Advance(BabyMonitorDispatcher.CheckTimeout);
        await dispatch.WaitAsync(Guard);

        await _access.ReceivedWithAnyArgs(1).CheckAsync(default, default(Guid?), default!, default);
        Sent().Select(x => (x.User, x.Message.Kind)).Should().Equal(users.Select(user => (user, BabyMonitorMessageKinds.Alert)));
        await _sessionStore.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
        _logger.Warnings.Should().ContainSingle(message => message.Contains("access check failed"));
        _logger.Warnings.Should().NotContain(message => message.Contains("abandoned"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_send_that_hangs_past_its_timeout_or_throws_is_logged_and_the_next_recipient_is_served(bool throws)
    {
        _sender.SendAsync(_first, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ => throws ? throw new InvalidOperationException("backplane down") : new TaskCompletionSource().Task);

        var dispatch = Dispatch(Alert());
        _time.Advance(BabyMonitorDispatcher.SendTimeout);
        await dispatch.WaitAsync(Guard);

        await _sender.Received(1).SendAsync(_second, Arg.Any<BabyMonitorMessage>(), Arg.Any<CancellationToken>());
        _logger.Warnings.Should().ContainSingle(message => message.Contains("delivery failed"));
        _logger.Warnings.Should().NotContain(message => message.Contains("abandoned"));
    }

    [Fact]
    public async Task A_member_who_lost_camera_access_receives_revoked_instead_of_the_alert_and_only_their_sessions_are_deleted()
    {
        Denies(_second);
        var kept = Session(_first, "phone"); var phone = Session(_second, "phone"); var tablet = Session(_second, "tablet");

        await DispatchSessions([kept, phone, tablet], _delivery.Token, Alert()).WaitAsync(Guard);

        var sent = Sent();
        sent.Where(x => x.User == _first).Select(x => x.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Alert);
        var revoked = sent.Where(x => x.User == _second).Select(x => x.Message).Should().ContainSingle().Subject;
        (revoked.Kind, revoked.Reason, revoked.ProfileName, revoked.SentAtUtc).Should().Be((BabyMonitorMessageKinds.Revoked, BabyMonitorReasons.Access, "Nursery", Now));
        await _sessionStore.Received(1).DeleteAsync(_profileId, phone.SessionId, Arg.Any<CancellationToken>());
        await _sessionStore.Received(1).DeleteAsync(_profileId, tablet.SessionId, Arg.Any<CancellationToken>());
        await _sessionStore.DidNotReceive().DeleteAsync(_profileId, kept.SessionId, Arg.Any<CancellationToken>());
        _logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_revoked_member_is_told_once_however_many_messages_were_due_and_their_sessions_are_deleted_once()
    {
        Denies(_second);
        var revokedSession = Session(_second, "phone");

        await DispatchSessions([Session(_first, "phone"), revokedSession], _delivery.Token, Alert(), Health()).WaitAsync(Guard);

        var sent = Sent();
        sent.Where(x => x.User == _first).Select(x => x.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Alert, BabyMonitorMessageKinds.Health);
        sent.Where(x => x.User == _second).Select(x => x.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Revoked);
        await _access.Received(1).CheckAsync(_second, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await _sessionStore.Received(1).DeleteAsync(_profileId, revokedSession.SessionId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_member_the_audience_leaves_out_is_neither_checked_told_revoked_nor_stripped_of_sessions()
    {
        Denies(_second);

        var firstsSession = Session(_first, "phone");

        await DispatchSessions([firstsSession, Session(_second, "tablet")], _delivery.Token, TestFor(firstsSession.SessionId, _first)).WaitAsync(Guard);

        Sent().Select(x => x.User).Should().Equal(_first);
        await _access.DidNotReceive().CheckAsync(_second, Arg.Any<Guid?>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await _sessionStore.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
    }

    [Fact]
    public async Task A_recipient_whose_access_check_throws_still_gets_the_alert_is_not_revoked_and_keeps_their_sessions()
    {
        _access.CheckAsync(_first, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns<Task<BabyMonitorUseVerdict>>(_ => throw new InvalidOperationException("database unavailable"));

        await Dispatch(Alert()).WaitAsync(Guard);

        Sent().Select(x => (x.User, x.Message.Kind)).Should().Equal((_first, BabyMonitorMessageKinds.Alert), (_second, BabyMonitorMessageKinds.Alert));
        _logger.Warnings.Should().ContainSingle(message => message.Contains("access check failed"));
        await _sessionStore.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
    }

    [Fact]
    public async Task A_revoked_verdict_that_arrives_once_the_budget_is_spent_sends_and_deletes_nothing()
    {
        var session = Session(_first, "phone");
        _access.CheckAsync(_first, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { _delivery.Cancel(); return Task.FromResult(BabyMonitorUseVerdict.CameraNotViewable); });

        await DispatchSessions([session], _delivery.Token, Alert()).WaitAsync(Guard);

        await _sender.DidNotReceiveWithAnyArgs().SendAsync(default, default!, default);
        await _sessionStore.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
        _logger.Warnings.Should().ContainSingle(message => message.Contains("abandoned"));
    }

    [Fact]
    public async Task A_session_delete_that_hangs_is_cut_at_its_own_timeout_and_the_next_recipient_is_still_served()
    {
        Denies(_first);
        _sessionStore.DeleteAsync(_profileId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource().Task);

        var dispatch = Dispatch(Alert());
        _time.Advance(BabyMonitorDispatcher.DeleteTimeout);
        await dispatch.WaitAsync(Guard);

        Sent().Select(x => (x.User, x.Message.Kind)).Should().Equal((_first, BabyMonitorMessageKinds.Revoked), (_second, BabyMonitorMessageKinds.Alert));
        _logger.Warnings.Should().ContainSingle(message => message.Contains("could not delete"));
        _logger.Warnings.Should().NotContain(message => message.Contains("abandoned"));
    }

    [Fact]
    public async Task A_session_delete_that_throws_is_logged_and_the_next_recipient_is_still_served()
    {
        Denies(_first);
        _sessionStore.DeleteAsync(_profileId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromException(new InvalidOperationException("redis down")));

        await Dispatch(Alert()).WaitAsync(Guard);

        Sent().Select(x => (x.User, x.Message.Kind)).Should().Equal((_first, BabyMonitorMessageKinds.Revoked), (_second, BabyMonitorMessageKinds.Alert));
        _logger.Warnings.Should().ContainSingle(message => message.Contains("could not delete"));
    }

    [Fact]
    public async Task A_session_delete_that_spends_the_budget_ends_the_dispatch_and_abandons_the_rest_with_one_warning()
    {
        Denies(_first);
        _sessionStore.DeleteAsync(_profileId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => { _delivery.Cancel(); return new TaskCompletionSource().Task; });

        await Dispatch(Alert()).WaitAsync(Guard);

        Sent().Select(x => (x.User, x.Message.Kind)).Should().Equal((_first, BabyMonitorMessageKinds.Revoked));
        _logger.Warnings.Should().ContainSingle(message => message.Contains("abandoned"));
        _logger.Warnings.Should().NotContain(message => message.Contains("could not delete"));
    }

    [Fact]
    public async Task A_member_the_snapshot_does_not_list_but_the_database_confirms_is_neither_revoked_nor_stripped_of_sessions()
    {
        var added = Session(_second, "phone");
        _access.CheckAsync(_second, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorUseVerdict.NotMember);
        _access.CheckAsync(_second, _profileId, Arg.Any<CancellationToken>()).Returns(new BabyMonitorUseResult(BabyMonitorUseVerdict.Allowed, null, null));

        await DispatchSessions([Session(_first, "phone"), added], _delivery.Token, Alert()).WaitAsync(Guard);

        Sent().Where(x => x.User == _second).Select(x => x.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Alert);
        await _sessionStore.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
    }

    [Fact]
    public async Task A_member_the_snapshot_does_not_list_and_the_database_denies_is_revoked_and_their_sessions_are_deleted()
    {
        var removed = Session(_second, "phone");
        _access.CheckAsync(_second, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorUseVerdict.NotMember);
        _access.CheckAsync(_second, _profileId, Arg.Any<CancellationToken>()).Returns(new BabyMonitorUseResult(BabyMonitorUseVerdict.NotMember, null, null));

        await DispatchSessions([Session(_first, "phone"), removed], _delivery.Token, Alert()).WaitAsync(Guard);

        Sent().Where(x => x.User == _second).Select(x => x.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Revoked);
        await _sessionStore.Received(1).DeleteAsync(_profileId, removed.SessionId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_test_message_reaches_only_its_sessions_user()
    {
        var mine = Session(_first, "phone");

        await DispatchSessions([mine, Session(_second, "phone")], _delivery.Token, TestFor(mine.SessionId, _first)).WaitAsync(Guard);

        var delivered = Sent().Should().ContainSingle().Subject;
        (delivered.User, delivered.Message.Kind, delivered.Message.SessionId).Should().Be((_first, BabyMonitorMessageKinds.Test, mine.SessionId));
    }

    [Fact]
    public async Task A_test_message_is_dropped_when_its_session_belongs_to_another_user_or_is_no_longer_live()
    {
        var firstsSession = Session(_first, "phone");

        await DispatchSessions([firstsSession, Session(_second, "phone")], _delivery.Token,
            TestFor(firstsSession.SessionId, _second), TestFor(Guid.NewGuid(), _first)).WaitAsync(Guard);

        await _sender.DidNotReceiveWithAnyArgs().SendAsync(default, default!, default);
    }

    private Task Dispatch(params BabyMonitorOutgoing[] outgoing) => DispatchTo([_first, _second], _delivery.Token, outgoing);

    private Task DispatchTo(Guid[] users, CancellationToken delivery, params BabyMonitorOutgoing[] outgoing)
        => DispatchSessions(users.Select(user => new BabyMonitorSessionRecord(Guid.NewGuid(), user, user.ToString())).ToArray(), delivery, outgoing);

    private Task DispatchSessions(IReadOnlyList<BabyMonitorSessionRecord> live, CancellationToken delivery, params BabyMonitorOutgoing[] outgoing)
    {
        var profile = new BabyMonitorProfileSnapshot(_profileId, "Nursery", outgoing.Any(item => item.Message.Kind == BabyMonitorMessageKinds.Ended) ? null : _camera,
            live.Select(session => session.UserId).Distinct().ToDictionary(user => user, user => "Member"),
            new BabyMonitorRules(Guid.NewGuid(), 1, _camera, new HashSet<string>(["crying"]), 1, TimeSpan.Zero, .5, false, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3), null));
        var dispatcher = new BabyMonitorDispatcher(_provider.GetRequiredService<IServiceScopeFactory>(), _sender, _sessionStore, _time, _logger);
        return dispatcher.DispatchAsync(profile, new BabyMonitorSessionList(live, []), outgoing, delivery);
    }

    private void Denies(Guid user) => _access.CheckAsync(user, _camera, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorUseVerdict.CameraNotViewable);

    private static BabyMonitorSessionRecord Session(Guid user, string installation) => new(Guid.NewGuid(), user, installation);

    private IReadOnlyList<(Guid User, BabyMonitorMessage Message)> Sent()
        => _sender.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IBabyMonitorMessageSender.SendAsync))
            .Select(call => ((Guid)call.GetArguments()[0]!, (BabyMonitorMessage)call.GetArguments()[1]!)).ToArray();

    private static Task WaitUntil(Func<bool> condition) => Spin.UntilAsync(condition, Guard);

    private static BabyMonitorOutgoing Alert() => new(new BabyMonitorMessage(Guid.Empty, BabyMonitorMessageKinds.Alert, Now), BabyMonitorAudience.AllLive);
    private static BabyMonitorOutgoing Health() => new(new BabyMonitorMessage(Guid.Empty, BabyMonitorMessageKinds.Health, Now), BabyMonitorAudience.AllLive);
    private static BabyMonitorOutgoing TestFor(Guid session, Guid user) => new(new BabyMonitorMessage(Guid.Empty, BabyMonitorMessageKinds.Test, Now) { SessionId = session }, BabyMonitorAudience.SessionOwner, session, user);
    private static BabyMonitorOutgoing Ended() => new(new BabyMonitorMessage(Guid.Empty, BabyMonitorMessageKinds.Ended, Now) { Reason = BabyMonitorReasons.ProfileChanged }, BabyMonitorAudience.AllLive);

    private sealed class CapturingLogger : ILogger<BabyMonitorDispatcher>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        { if (level == LogLevel.Warning) Warnings.Add(formatter(state, error)); }
    }
}
