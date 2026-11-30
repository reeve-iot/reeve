using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class AlertSignInSessionStoreTests
{
    [Fact]
    public async Task Creating_a_session_records_the_sign_in_for_that_user_at_the_clock_time()
    {
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-10-10T10:00:00Z");
        var user = new CurrentUserResponse(userId, "operator", "Operator", null, false, [], []);
        var sessions = Substitute.For<ISessionStore>();
        sessions.CreateSessionAsync(userId, user, null, null, null, Arg.Any<CancellationToken>()).Returns("sid");
        var state = Substitute.For<IAlertSignInStateStore>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        var decorator = new AlertSignInSessionStore(sessions, state, clock, NullLogger<AlertSignInSessionStore>.Instance);

        var result = await decorator.CreateSessionAsync(userId, user);

        result.Should().Be("sid");
        await state.Received(1).RecordSignInAsync(userId, now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failure_to_record_the_sign_in_does_not_fail_the_sign_in()
    {
        var userId = Guid.NewGuid();
        var user = new CurrentUserResponse(userId, "operator", "Operator", null, false, [], []);
        var sessions = Substitute.For<ISessionStore>();
        sessions.CreateSessionAsync(userId, user, null, null, null, Arg.Any<CancellationToken>()).Returns("sid");
        var state = Substitute.For<IAlertSignInStateStore>();
        state.RecordSignInAsync(userId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("db down")));
        var clock = Substitute.For<ISystemClock>();
        var decorator = new AlertSignInSessionStore(sessions, state, clock, NullLogger<AlertSignInSessionStore>.Instance);

        var result = await decorator.CreateSessionAsync(userId, user);

        result.Should().Be("sid");
    }
}
