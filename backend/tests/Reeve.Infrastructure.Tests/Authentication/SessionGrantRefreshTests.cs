using System.Net.Sockets;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Npgsql;
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SessionGrantRefreshTests : IDisposable
{
    private const int IntervalMinutes = 60;
    private const string SessionId = "session-a";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(IntervalMinutes);

    private readonly ISessionStore sessionStore = Substitute.For<ISessionStore>();
    private readonly IUserGrantSource grantSource = Substitute.For<IUserGrantSource>();
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly SessionSlideThrottle throttle;
    private readonly Guid userId = Guid.NewGuid();
    private readonly ReeveDbContext unusedDbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused.invalid").Options);

    private StoredSession stored;

    public SessionGrantRefreshTests()
    {
        throttle = new SessionSlideThrottle(cache, Options.Create(new RedisOptions { SessionSlideIntervalMinutes = IntervalMinutes }));
        stored = new StoredSession(
            userId,
            new CurrentUserResponse(userId, "taylor", "Taylor", null, false, ["Household Member"], ["devices.view"]),
            clock.GetUtcNow());
        sessionStore.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns(_ => stored);
        sessionStore.ReplaceSessionUserAsync(SessionId, Arg.Any<CurrentUserResponse>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                stored = stored with { User = call.ArgAt<CurrentUserResponse>(1) };
                return true;
            });
    }

    public void Dispose()
    {
        cache.Dispose();
        unusedDbContext.Dispose();
    }

    [Fact]
    public async Task A_grant_the_database_gained_is_honoured_by_the_request_that_finds_it()
    {
        DatabaseHolds(["Household Member"], ["devices.view", "scenes.control"]);

        var principal = await AuthenticateAsync();

        principal.HasClaim(AuthenticationConstants.PermissionsClaim, "scenes.control").Should().BeTrue();
        stored.User.Permissions.Should().Contain("scenes.control", "the next request on any replica reads the refreshed snapshot");
    }

    [Fact]
    public async Task A_grant_the_database_lost_is_refused_once_the_interval_has_passed()
    {
        stored = stored with { User = stored.User with { Permissions = ["devices.view", "scenes.control"] } };
        DatabaseHolds(["Household Member"], ["devices.view", "scenes.control"]);
        await AuthenticateAsync();
        DatabaseHolds(["Household Member"], ["devices.view"]);
        clock.Advance(Interval);

        var principal = await AuthenticateAsync();

        principal.HasClaim(AuthenticationConstants.PermissionsClaim, "scenes.control").Should().BeFalse();
        principal.HasClaim(AuthenticationConstants.PermissionsClaim, "devices.view").Should().BeTrue();
    }

    [Fact]
    public async Task The_database_is_not_read_again_inside_the_interval_and_is_once_it_passes()
    {
        DatabaseHolds(["Household Member"], ["devices.view"]);
        await AuthenticateAsync();
        DatabaseHolds(["Household Member"], ["devices.view", "scenes.control"]);
        clock.Advance(Interval - TimeSpan.FromMinutes(1));

        var inside = await AuthenticateAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        var after = await AuthenticateAsync();

        inside.HasClaim(AuthenticationConstants.PermissionsClaim, "scenes.control").Should().BeFalse();
        after.HasClaim(AuthenticationConstants.PermissionsClaim, "scenes.control").Should().BeTrue();
        await grantSource.Received(2).ReadAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Grants_the_session_already_holds_are_not_written_back()
    {
        DatabaseHolds(["Household Member"], ["devices.view"]);

        await AuthenticateAsync();

        await sessionStore.DidNotReceive().ReplaceSessionUserAsync(Arg.Any<string>(), Arg.Any<CurrentUserResponse>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_user_who_can_no_longer_sign_in_has_the_session_refused_and_removed()
    {
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns((UserGrants?)null);

        var result = await TryAuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        await sessionStore.Received(1).DeleteSessionAsync(SessionId, userId, Arg.Any<CancellationToken>());
        await sessionStore.DidNotReceive().ReplaceSessionUserAsync(Arg.Any<string>(), Arg.Any<CurrentUserResponse>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refused_user_is_asked_about_again_by_the_next_request_not_after_an_interval()
    {
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns((UserGrants?)null);
        await TryAuthenticateAsync();
        clock.Advance(TimeSpan.FromMinutes(1));

        var result = await TryAuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        await grantSource.Received(2).ReadAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_session_revoked_while_its_grants_were_refreshed_still_answers_from_the_database()
    {
        DatabaseHolds(["Household Member"], ["devices.view", "scenes.control"]);
        sessionStore.ReplaceSessionUserAsync(SessionId, Arg.Any<CurrentUserResponse>(), Arg.Any<CancellationToken>()).Returns(false);

        var principal = await AuthenticateAsync();

        principal.HasClaim(AuthenticationConstants.PermissionsClaim, "scenes.control").Should().BeTrue();
        stored.User.Permissions.Should().NotContain("scenes.control");
    }

    [Fact]
    public async Task A_due_slide_the_database_cannot_answer_keeps_the_expiry_and_serves_the_snapshot()
    {
        DatabaseIsDown();

        var principal = await AuthenticateAsync();

        principal.HasClaim(AuthenticationConstants.PermissionsClaim, "devices.view").Should().BeTrue();
        await sessionStore.DidNotReceive().RefreshSessionTtlAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_slide_the_database_could_not_answer_is_retried_after_a_minute_not_by_every_request()
    {
        DatabaseIsDown();
        await AuthenticateAsync();
        clock.Advance(TimeSpan.FromSeconds(59));

        await AuthenticateAsync();
        await grantSource.Received(1).ReadAsync(userId, Arg.Any<CancellationToken>());
        clock.Advance(TimeSpan.FromSeconds(1));
        DatabaseHolds(["Household Member"], ["devices.view"]);
        await AuthenticateAsync();

        await sessionStore.Received(1).RefreshSessionTtlAsync(SessionId, userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_database_that_refuses_the_connection_while_an_unknown_user_is_looked_up_skips_the_slide()
    {
        await using var unreachable = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Timeout=5;Pooling=false").Options);

        var result = await TryAuthenticateAsync(new SnapshotUserGrantSource(
            AccessViews.Of(AccessState.Build(new AccessRows([], [], [], [], []))), unreachable));

        result.Succeeded.Should().BeTrue();
        await sessionStore.DidNotReceive().RefreshSessionTtlAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_session_removed_from_the_store_is_refused_while_the_database_is_down()
    {
        DatabaseIsDown();
        sessionStore.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns((StoredSession?)null);

        var result = await TryAuthenticateAsync();

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task A_database_error_that_is_not_an_outage_still_fails_the_request()
    {
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PostgresException("relation does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable));

        var act = () => TryAuthenticateAsync();

        await act.Should().ThrowAsync<PostgresException>();
        await sessionStore.DidNotReceive().RefreshSessionTtlAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private void DatabaseIsDown() =>
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused)));

    private void DatabaseHolds(string[] roles, string[] permissions) =>
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns(new UserGrants(roles, permissions));

    private async Task<System.Security.Claims.ClaimsPrincipal> AuthenticateAsync()
    {
        var result = await TryAuthenticateAsync();
        result.Succeeded.Should().BeTrue();
        return result.Principal!;
    }

    private Task<AuthenticateResult> TryAuthenticateAsync() => TryAuthenticateAsync(grantSource);

    private async Task<AuthenticateResult> TryAuthenticateAsync(IUserGrantSource grants)
    {
        var options = new SessionCookieAuthenticationOptions { TimeProvider = clock };
        var optionsMonitor = Substitute.For<IOptionsMonitor<SessionCookieAuthenticationOptions>>();
        optionsMonitor.Get(Arg.Any<string>()).Returns(options);
        optionsMonitor.CurrentValue.Returns(options);

        var handler = new SessionCookieAuthenticationHandler(
            optionsMonitor,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            sessionStore,
            Substitute.For<IOidcRefreshLease>(),
            Substitute.For<Reeve.Application.Configuration.IOidcSettingsReader>(),
            Substitute.For<IOidcBackchannelClient>(),
            unusedDbContext,
            throttle,
            new OidcRoleSyncGate(Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>()),
            grants);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={SessionId}";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)),
            httpContext);

        return await handler.AuthenticateAsync();
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
