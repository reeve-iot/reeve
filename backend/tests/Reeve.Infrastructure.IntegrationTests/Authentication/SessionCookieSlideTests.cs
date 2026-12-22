using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class SessionCookieSlideTests : IAsyncLifetime
{
    private static readonly Guid UserId = Guid.NewGuid();

    private readonly SessionReplicas replicas = new($"session-slide-{Guid.NewGuid():N}");
    private readonly IUserGrantSource grants = Substitute.For<IUserGrantSource>();
    private SessionReplica replica = null!;
    private ReeveDbContext db = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await replicas.CreateDatabaseAsync();
        await db.SeedUserAsync(UserId);
        replica = replicas.Add();
    }

    public async ValueTask DisposeAsync()
    {
        await db.DisposeAsync();
        await replicas.DisposeAsync();
    }

    [Fact]
    public async Task The_expiry_moves_once_the_interval_has_passed_and_the_cookie_is_sent_again()
    {
        var sessionId = await SignInAsync();
        var signedInAt = replicas.Clock.GetUtcNow();

        replicas.Clock.Advance(SessionReplicas.SlideInterval - TimeSpan.FromSeconds(1));
        (await AuthenticateAsync(sessionId)).CookieSent.Should().BeFalse();
        (await ExpiryAsync()).Should().Be(signedInAt + SessionReplicas.Lifetime);

        replicas.Clock.Advance(TimeSpan.FromSeconds(1));
        (await AuthenticateAsync(sessionId)).CookieSent.Should().BeTrue();
        (await ExpiryAsync()).Should().Be(replicas.Clock.GetUtcNow() + SessionReplicas.Lifetime);

        (await AuthenticateAsync(sessionId)).CookieSent.Should().BeFalse("the interval starts again");
    }

    [Fact]
    public async Task A_slide_the_database_cannot_answer_is_skipped_and_made_up_for_when_it_answers()
    {
        var sessionId = await SignInAsync();
        replicas.Clock.Advance(SessionReplicas.SlideInterval - TimeSpan.FromSeconds(1));
        await AuthenticateAsync(sessionId);
        replica.DatabaseIsAway = true;
        replicas.Clock.Advance(TimeSpan.FromSeconds(1));

        var duringTheOutage = await AuthenticateAsync(sessionId);
        duringTheOutage.Result.Succeeded.Should().BeTrue();
        duringTheOutage.CookieSent.Should().BeFalse();

        replica.DatabaseIsAway = false;
        replicas.Clock.Advance(TimeSpan.FromSeconds(30));
        (await AuthenticateAsync(sessionId)).CookieSent.Should().BeTrue();
    }

    [Fact]
    public async Task A_signed_out_session_is_refused_at_once()
    {
        var sessionId = await SignInAsync();
        (await AuthenticateAsync(sessionId)).Result.Succeeded.Should().BeTrue();

        await replica.Store.DeleteSessionAsync(sessionId, UserId, Token);

        (await AuthenticateAsync(sessionId)).Result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task A_user_signed_out_everywhere_is_refused_at_once()
    {
        var sessionId = await SignInAsync();
        (await AuthenticateAsync(sessionId)).Result.Succeeded.Should().BeTrue();

        await replica.Store.DeleteAllUserSessionsAsync(UserId, Token);

        (await AuthenticateAsync(sessionId)).Result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task An_inactive_user_is_refused_and_the_session_row_is_gone()
    {
        var sessionId = await SignInAsync();
        await db.Users.Where(user => user.Id == UserId)
            .ExecuteUpdateAsync(user => user.SetProperty(entity => entity.Status, UserStatus.Disabled), Token);

        (await AuthenticateAsync(sessionId)).Result.Succeeded.Should().BeFalse();

        (await db.UserSessions.CountAsync(Token)).Should().Be(0);
    }

    [Fact]
    public async Task A_user_who_can_no_longer_sign_in_loses_the_session_although_a_copy_is_fresh()
    {
        var sessionId = await SignInAsync();
        await replica.Store.GetSessionAsync(sessionId, Token);
        grants.ReadAsync(UserId, Arg.Any<CancellationToken>()).Returns((UserGrants?)null);

        (await AuthenticateAsync(sessionId, new AccessRows([], [], [], [], []))).Result.Succeeded.Should().BeFalse();

        (await db.UserSessions.CountAsync(Token)).Should().Be(0);
    }

    private Task<string> SignInAsync() =>
        replica.Store.CreateSessionAsync(UserId, SessionReplicas.UserFor(UserId), cancellationToken: Token);

    private Task<DateTimeOffset> ExpiryAsync() => db.UserSessions.AsNoTracking().Select(row => row.ExpiresAt).SingleAsync(Token);

    private async Task<(AuthenticateResult Result, bool CookieSent)> AuthenticateAsync(string sessionId, AccessRows? rows = null)
    {
        var options = new SessionCookieAuthenticationOptions { TimeProvider = replicas.Clock };
        var optionsMonitor = Substitute.For<IOptionsMonitor<SessionCookieAuthenticationOptions>>();
        optionsMonitor.Get(Arg.Any<string>()).Returns(options);
        var access = Substitute.For<IConfigView<AccessState>>();
        access.TryGet().Returns(AccessState.Build(
            rows ?? new AccessRows([(UserId, UserStatus.Active)], [(UserId, "devices.view")], [], [], []), 1));

        var handler = new SessionCookieAuthenticationHandler(
            optionsMonitor, NullLoggerFactory.Instance, UrlEncoder.Default, replica.Store,
            SessionReplicas.Settings, access, grants, Substitute.For<IOidcSessionRefresh>());
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={sessionId}";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)), context);

        var result = await handler.AuthenticateAsync();
        return (result, context.Response.Headers.SetCookie.Count != 0);
    }
}
