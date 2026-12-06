using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorSessionServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private readonly Guid _profile = Guid.NewGuid(), _user = Guid.NewGuid(), _session = Guid.NewGuid();
    private readonly ReeveDbContext _db;
    private readonly IBabyMonitorUseAccess _useAccess = Substitute.For<IBabyMonitorUseAccess>();
    private readonly IBabyMonitorSessionStore _sessions = Substitute.For<IBabyMonitorSessionStore>();
    private readonly IBabyMonitorStream _stream = Substitute.For<IBabyMonitorStream>();
    private readonly IBabyMonitorStateStore _states = Substitute.For<IBabyMonitorStateStore>();
    private readonly IDatabase _redisDatabase = Substitute.For<IDatabase>();
    private readonly FakeRedisClaims _claims = new();
    private readonly WarningLogger _logger = new();

    public BabyMonitorSessionServiceTests()
    {
        _db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _useAccess.CheckAsync(_user, _profile, Arg.Any<CancellationToken>()).Returns(new BabyMonitorUseResult(BabyMonitorUseVerdict.Allowed, null, null));
        _sessions.GetAsync(_profile, _session, Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionRecord(_session, _user, "phone"));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Acknowledging_an_episode_that_is_not_the_current_one_is_refused_and_nothing_is_appended()
    {
        var current = Guid.NewGuid();
        StoredEpisode(current, acknowledged: false);

        var act = () => Service().AcknowledgeAsync(_user, _profile, Guid.NewGuid(), CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorEpisodeNotCurrentException>();
        await _stream.DidNotReceiveWithAnyArgs().AppendAcknowledgeAsync(default, default, default, default);
    }

    [Fact]
    public async Task Acknowledging_when_no_episode_is_open_is_refused()
    {
        _states.ReadAsync(_profile, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead(null, null));

        var act = () => Service().AcknowledgeAsync(_user, _profile, Guid.NewGuid(), CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorEpisodeNotCurrentException>();
    }

    [Fact]
    public async Task Acknowledging_the_current_unacknowledged_episode_appends_the_command_once()
    {
        var current = Guid.NewGuid();
        StoredEpisode(current, acknowledged: false);

        await Service().AcknowledgeAsync(_user, _profile, current, CancellationToken.None);

        await _stream.Received(1).AppendAcknowledgeAsync(_profile, current, _user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Acknowledging_an_already_acknowledged_episode_succeeds_without_appending()
    {
        var current = Guid.NewGuid();
        StoredEpisode(current, acknowledged: true);

        await Service().AcknowledgeAsync(_user, _profile, current, CancellationToken.None);

        await _stream.DidNotReceiveWithAnyArgs().AppendAcknowledgeAsync(default, default, default, default);
    }

    [Fact]
    public async Task Acknowledging_without_access_to_the_profile_answers_not_found_and_reads_no_state()
    {
        _useAccess.CheckAsync(_user, _profile, Arg.Any<CancellationToken>()).Returns(new BabyMonitorUseResult(BabyMonitorUseVerdict.NotMember, null, null));

        var act = () => Service().AcknowledgeAsync(_user, _profile, Guid.NewGuid(), CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorProfileNotFoundException>();
        await _states.DidNotReceiveWithAnyArgs().ReadAsync(default, default);
    }

    [Fact]
    public async Task A_second_test_alert_inside_the_cooldown_is_rate_limited_and_appends_nothing()
    {
        var service = Service();

        await service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);
        var second = () => service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await second.Should().ThrowAsync<BabyMonitorTestAlertRateLimitedException>();
        await _stream.Received(1).AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>());
        _claims.Calls.Should().NotBeEmpty().And.AllSatisfy(call => call.Ttl.Should().Be(TimeSpan.FromSeconds(new BabyMonitorOptions().TestAlertCooldownSeconds)));
    }

    [Fact]
    public async Task Test_alerts_of_two_sessions_do_not_share_a_cooldown()
    {
        var other = Guid.NewGuid();
        _sessions.GetAsync(_profile, other, Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionRecord(other, _user, "tablet"));
        var service = Service();

        await service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);
        await service.RequestTestAlertAsync(_user, _profile, other, CancellationToken.None);

        await _stream.Received(1).AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>());
        await _stream.Received(1).AppendTestAsync(_profile, other, _user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_test_alert_for_another_users_or_an_unknown_session_answers_session_unknown_before_any_rate_limit_is_taken()
    {
        var other = Guid.NewGuid(); var foreign = Guid.NewGuid();
        _sessions.GetAsync(_profile, foreign, Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionRecord(foreign, other, "phone"));
        var service = Service();

        var anotherUsers = () => service.RequestTestAlertAsync(_user, _profile, foreign, CancellationToken.None);
        var unknown = () => service.RequestTestAlertAsync(_user, _profile, Guid.NewGuid(), CancellationToken.None);

        await anotherUsers.Should().ThrowAsync<BabyMonitorSessionUnknownException>();
        await unknown.Should().ThrowAsync<BabyMonitorSessionUnknownException>();
        _claims.Calls.Should().BeEmpty();
        await _stream.DidNotReceiveWithAnyArgs().AppendTestAsync(default, default, default, default);
        await _sessions.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
    }

    [Fact]
    public async Task A_test_alert_from_a_user_who_lost_access_deletes_their_session_and_answers_access_revoked()
    {
        _useAccess.CheckAsync(_user, _profile, Arg.Any<CancellationToken>()).Returns(new BabyMonitorUseResult(BabyMonitorUseVerdict.CameraNotViewable, null, null));

        var act = () => Service().RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorAccessRevokedException>();
        await _sessions.Received(1).DeleteAsync(_profile, _session, Arg.Any<CancellationToken>());
        await _stream.DidNotReceiveWithAnyArgs().AppendTestAsync(default, default, default, default);
    }

    [Fact]
    public async Task A_test_alert_whose_redis_fails_answers_unavailable()
    {
        _claims.Throw = new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE Operation against a key holding the wrong kind of value");

        var act = () => Service().RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorUnavailableException>();
        await _stream.DidNotReceiveWithAnyArgs().AppendTestAsync(default, default, default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_test_alert_on_a_replica_that_is_not_serving_or_whose_claim_is_undecided_answers_unavailable_and_appends_nothing(bool notServing)
    {
        _claims.Script = _ => notServing ? new ClaimResult.NotServing() : new ClaimResult.Unknown();

        var act = () => Service().RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorUnavailableException>();
        await _stream.DidNotReceiveWithAnyArgs().AppendTestAsync(default, default, default, default);
    }

    [Fact]
    public async Task A_test_alert_granted_while_redis_is_out_is_queued_and_its_failed_append_still_answers_unavailable()
    {
        _claims.Script = _ => new ClaimResult.Won(Guid.NewGuid());
        _stream.AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask, Task.FromException(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Unknown)));
        var service = Service();

        await service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);
        var second = () => service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await second.Should().ThrowAsync<BabyMonitorUnavailableException>();
        await _stream.Received(2).AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_test_alert_whose_append_fails_releases_the_cooldown_so_the_retry_is_queued_not_rate_limited()
    {
        _stream.AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Unknown)), Task.CompletedTask);
        var service = Service();

        var first = () => service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);
        await first.Should().ThrowAsync<BabyMonitorUnavailableException>();
        await service.RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await _stream.Received(2).AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>());
        _claims.Released.Should().ContainSingle();
    }

    [Fact]
    public async Task A_test_alert_whose_append_fails_still_answers_unavailable_when_the_cooldown_cannot_be_released()
    {
        _claims.ReleaseThrow = new CommitOutcomeUnknownException();
        _stream.AppendTestAsync(_profile, _session, _user, Arg.Any<CancellationToken>()).Returns(Task.FromException(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Unknown)));

        var act = () => Service().RequestTestAlertAsync(_user, _profile, _session, CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorUnavailableException>();
        _logger.Warnings.Should().ContainSingle(message => message.Contains("could not release"));
    }

    [Fact]
    public async Task With_the_deployment_option_off_starting_a_session_and_a_heartbeat_are_refused_before_any_store_is_touched()
    {
        var start = () => Service(enabled: false).StartAsync(_user, _profile, new BabyMonitorStartSessionRequest("phone"), CancellationToken.None);
        var heartbeat = () => Service(enabled: false).HeartbeatAsync(_user, _profile, _session, CancellationToken.None);

        await start.Should().ThrowAsync<BabyMonitorDisabledException>();
        await heartbeat.Should().ThrowAsync<BabyMonitorDisabledException>();
        await _sessions.DidNotReceiveWithAnyArgs().CreateAsync(default, default, default!, default);
        await _sessions.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
        await _states.DidNotReceiveWithAnyArgs().ReadAsync(default, default);
    }

    [Fact]
    public async Task A_heartbeat_whose_access_check_fails_renews_the_lease_and_logs_a_warning()
    {
        _useAccess.CheckAsync(_user, _profile, Arg.Any<CancellationToken>())
            .Returns<Task<BabyMonitorUseResult>>(_ => throw new InvalidOperationException("database unavailable"));
        _sessions.TryRenewAsync(_profile, _session, Arg.Any<CancellationToken>()).Returns(true);

        await Service().HeartbeatAsync(_user, _profile, _session, CancellationToken.None);

        await _sessions.Received(1).TryRenewAsync(_profile, _session, Arg.Any<CancellationToken>());
        await _sessions.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
        _logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task A_heartbeat_from_a_user_who_lost_access_deletes_the_session_and_renews_nothing()
    {
        _useAccess.CheckAsync(_user, _profile, Arg.Any<CancellationToken>()).Returns(new BabyMonitorUseResult(BabyMonitorUseVerdict.CameraNotViewable, null, null));

        var act = () => Service().HeartbeatAsync(_user, _profile, _session, CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorAccessRevokedException>();
        await _sessions.Received(1).DeleteAsync(_profile, _session, Arg.Any<CancellationToken>());
        await _sessions.DidNotReceiveWithAnyArgs().TryRenewAsync(default, default, default);
    }

    [Fact]
    public async Task Starting_a_session_still_answers_when_recording_the_start_fails_and_logs_a_warning()
    {
        var created = Guid.NewGuid();
        _sessions.CreateAsync(_profile, _user, "phone", Arg.Any<CancellationToken>()).Returns(created);
        _stream.AppendSessionStartedAsync(_profile, created, _user, Arg.Any<CancellationToken>()).Returns(_ => Task.FromException(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Unknown)));

        var response = await Service().StartAsync(_user, _profile, new BabyMonitorStartSessionRequest("phone"), CancellationToken.None);

        response.SessionId.Should().Be(created);
        _logger.Warnings.Should().ContainSingle();
    }

    private void StoredEpisode(Guid episodeId, bool acknowledged)
    {
        var episode = new BabyMonitorEpisode(episodeId, Now, BabyMonitorTrigger.Sound, "crying", Now, Now, 1, acknowledged ? _user : null, acknowledged ? Now : null);
        var machine = new BabyMonitorMachineState(1, Guid.NewGuid(), [], null, null, false, episode);
        _states.ReadAsync(_profile, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead("raw", new BabyMonitorStoredState(1, machine, "900-0", [], Guid.NewGuid())));
    }

    private BabyMonitorSessionService Service(bool enabled = true)
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_redisDatabase);
        var clock = Substitute.For<IBabyMonitorClock>();
        clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
        return new BabyMonitorSessionService(_db, Substitute.For<IAuthorizationService>(), null!, Substitute.For<ISystemClock>(), _useAccess, _sessions,
            new BabyMonitorStateReader(redis, clock, _db), _stream, _states, _claims, Options.Create(new BabyMonitorOptions { Enabled = enabled }), _logger);
    }

    private sealed class WarningLogger : ILogger<BabyMonitorSessionService>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        { if (level == LogLevel.Warning) Warnings.Add(formatter(state, error)); }
    }
}
