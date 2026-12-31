using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorSessionServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private readonly Guid profile = Guid.NewGuid(), user = Guid.NewGuid(), session = Guid.NewGuid();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options);
    private readonly IBabyMonitorUseAccess access = Substitute.For<IBabyMonitorUseAccess>();
    private readonly FakeBabyMonitorCluster cluster = new();
    private readonly BabyMonitorTestLogger<BabyMonitorSessionService> log = new();

    public BabyMonitorSessionServiceTests() => Access(BabyMonitorUseVerdict.Allowed);

    private IBabyMonitorProfileGrain Room => cluster.Of(profile);

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_started_session_answers_with_the_state_of_the_room_and_the_names_of_its_members()
    {
        var episode = new BabyMonitorSavedEpisode
        {
            Id = Guid.NewGuid(), StartedAt = Now, FromSound = false, LastActivityAt = Now, LastRingAt = Now, RingCount = 7, AcknowledgedBy = user, AcknowledgedAt = Now,
        };
        Room.StartSessionAsync(user, "phone").Returns(new BabyMonitorSessionStart
        {
            SessionId = session,
            State = new BabyMonitorRoomView { At = Now, EvaluatedAt = Now, Episode = episode, Health = ["no-picture"], MemberNames = new() { [user] = "Alex" } },
        });

        var answer = await Service().StartAsync(user, profile, new BabyMonitorStartSessionRequest("phone"));

        answer.SessionId.Should().Be(session);
        answer.State.Health.Should().Equal("no-picture");
        answer.State.EvaluatorLastCommittedAtUtc.Should().Be(Now);
        answer.State.Episode.Should().Match<BabyMonitorEpisodeResponse>(open =>
            open.EpisodeId == episode.Id && open.Trigger == BabyMonitorTriggers.Motion && open.RingCount == 7 && open.Acknowledged && open.AcknowledgedByDisplayName == "Alex");
    }

    [Fact]
    public async Task A_room_that_is_full_or_gone_refuses_the_session()
    {
        Room.StartSessionAsync(user, "phone").Returns(
            new BabyMonitorSessionStart { Outcome = BabyMonitorSessionStartOutcome.LimitReached },
            new BabyMonitorSessionStart { Outcome = BabyMonitorSessionStartOutcome.NoProfile });
        var start = () => Service().StartAsync(user, profile, new BabyMonitorStartSessionRequest("phone"));

        await start.Should().ThrowAsync<BabyMonitorSessionLimitException>();
        await start.Should().ThrowAsync<BabyMonitorProfileNotFoundException>();
    }

    [Fact]
    public async Task A_room_that_does_not_answer_makes_every_call_unavailable()
    {
        Room.StartSessionAsync(default, default!).ThrowsAsyncForAnyArgs(new TimeoutException());
        Room.HeartbeatAsync(default, default).ThrowsAsyncForAnyArgs(new TimeoutException());
        Room.GetStateAsync().ThrowsAsync(new TimeoutException());
        Room.AcknowledgeAsync(default, default).ThrowsAsyncForAnyArgs(new TimeoutException());
        Room.TestAlertAsync(default, default).ThrowsAsyncForAnyArgs(new TimeoutException());
        var service = Service();

        foreach (var call in new Func<Task>[]
        {
            () => service.StartAsync(user, profile, new BabyMonitorStartSessionRequest("phone")),
            () => service.HeartbeatAsync(user, profile, session),
            () => service.GetStateAsync(user, profile),
            () => service.AcknowledgeAsync(user, profile, Guid.NewGuid()),
            () => service.RequestTestAlertAsync(user, profile, session),
        })
        {
            await call.Should().ThrowAsync<BabyMonitorUnavailableException>();
        }
    }

    [Fact]
    public async Task Without_access_to_the_profile_the_room_is_not_asked()
    {
        Access(BabyMonitorUseVerdict.NotMember);
        var service = Service();

        await service.Invoking(it => it.AcknowledgeAsync(user, profile, Guid.NewGuid())).Should().ThrowAsync<BabyMonitorProfileNotFoundException>();
        await service.Invoking(it => it.GetStateAsync(user, profile)).Should().ThrowAsync<BabyMonitorProfileNotFoundException>();

        Room.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task With_the_deployment_option_off_nothing_is_asked()
    {
        var service = Service(enabled: false);

        await service.Invoking(it => it.StartAsync(user, profile, new BabyMonitorStartSessionRequest("phone"))).Should().ThrowAsync<BabyMonitorDisabledException>();
        await service.Invoking(it => it.HeartbeatAsync(user, profile, session)).Should().ThrowAsync<BabyMonitorDisabledException>();

        Room.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_heartbeat_before_the_configuration_is_loaded_renews_the_session_and_logs_a_warning()
    {
        NotLoaded();
        Room.HeartbeatAsync(session, user).Returns(new BabyMonitorRoomView { At = Now });

        (await Service().HeartbeatAsync(user, profile, session)).ServerTimeUtc.Should().Be(Now);

        log.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Before_the_configuration_is_loaded_every_other_call_fails_without_asking_the_room()
    {
        NotLoaded();
        var service = Service();

        foreach (var call in new Func<Task>[]
        {
            () => service.StartAsync(user, profile, new BabyMonitorStartSessionRequest("phone")),
            () => service.GetStateAsync(user, profile),
            () => service.AcknowledgeAsync(user, profile, Guid.NewGuid()),
            () => service.RequestTestAlertAsync(user, profile, session),
        })
        {
            await call.Should().ThrowAsync<ConfigurationNotLoadedException>();
        }

        Room.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_user_who_lost_access_loses_the_session_and_only_the_first_call_says_why(bool heartbeat)
    {
        Access(BabyMonitorUseVerdict.CameraNotViewable);
        Room.EndSessionAsync(session, user).Returns(BabyMonitorSessionEnd.Ended, BabyMonitorSessionEnd.Missing);
        var service = Service();
        Func<Task> call = heartbeat
            ? () => service.HeartbeatAsync(user, profile, session)
            : () => service.RequestTestAlertAsync(user, profile, session);

        await call.Should().ThrowAsync<BabyMonitorAccessRevokedException>();
        await call.Should().ThrowAsync<BabyMonitorSessionUnknownException>();

        await Room.DidNotReceiveWithAnyArgs().HeartbeatAsync(default, default);
        await Room.DidNotReceiveWithAnyArgs().TestAlertAsync(default, default);
    }

    [Fact]
    public async Task A_session_that_is_not_the_callers_is_unknown_and_one_that_is_gone_ends_silently()
    {
        Room.EndSessionAsync(session, user).Returns(BabyMonitorSessionEnd.NotYours, BabyMonitorSessionEnd.Missing);
        Room.HeartbeatAsync(session, user).Returns((BabyMonitorRoomView?)null);
        var service = Service();
        var end = () => service.EndAsync(user, profile, session);

        await end.Should().ThrowAsync<BabyMonitorSessionUnknownException>();
        await end.Should().NotThrowAsync();
        await service.Invoking(it => it.HeartbeatAsync(user, profile, session)).Should().ThrowAsync<BabyMonitorSessionUnknownException>();
    }

    [Fact]
    public async Task What_the_room_refuses_reaches_the_caller_as_its_own_error()
    {
        Room.AcknowledgeAsync(default, default).ReturnsForAnyArgs(false);
        Room.TestAlertAsync(session, user).Returns(BabyMonitorTestAlert.TooSoon, BabyMonitorTestAlert.SessionUnknown, BabyMonitorTestAlert.Sent);
        var service = Service();
        var test = () => service.RequestTestAlertAsync(user, profile, session);

        await service.Invoking(it => it.AcknowledgeAsync(user, profile, Guid.NewGuid())).Should().ThrowAsync<BabyMonitorEpisodeNotCurrentException>();
        await test.Should().ThrowAsync<BabyMonitorTestAlertRateLimitedException>();
        await test.Should().ThrowAsync<BabyMonitorSessionUnknownException>();
        await test.Should().NotThrowAsync();
    }

    private void Access(BabyMonitorUseVerdict verdict) =>
        access.CheckAsync(user, profile, Arg.Any<CancellationToken>()).Returns(verdict);

    private void NotLoaded() =>
        access.CheckAsync(user, profile, Arg.Any<CancellationToken>()).ThrowsAsync(new ConfigurationNotLoadedException("BabyMonitor"));

    private BabyMonitorSessionService Service(bool enabled = true) =>
        new(db, Substitute.For<IAuthorizationService>(), null!, Substitute.For<ISystemClock>(), access, cluster,
            Options.Create(new BabyMonitorOptions { Enabled = enabled }), log);
}
