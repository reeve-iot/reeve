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
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SessionCookieSlideThrottleTests : IDisposable
{
    private const int IntervalMinutes = 60;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(IntervalMinutes);

    private readonly ISessionStore sessionStore = Substitute.For<ISessionStore>();
    private readonly IUserGrantSource grantSource = Substitute.For<IUserGrantSource>();
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 9, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly SessionSlideThrottle throttle;
    private readonly Dictionary<string, Guid> userIds = [];
    private readonly ReeveDbContext unusedDbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused.invalid").Options);

    public SessionCookieSlideThrottleTests()
    {
        throttle = new SessionSlideThrottle(cache, Options.Create(new RedisOptions { SessionSlideIntervalMinutes = IntervalMinutes }));
        SeedSession("session-a");
        SeedSession("session-b");
    }

    public void Dispose()
    {
        cache.Dispose();
        unusedDbContext.Dispose();
    }

    [Fact]
    public async Task The_first_request_slides_the_session_and_reissues_the_cookie()
    {
        var (result, response) = await AuthenticateAsync("session-a");

        result.Succeeded.Should().BeTrue();
        await sessionStore.Received(1).RefreshSessionTtlAsync("session-a", UserIdOf("session-a"), Arg.Any<CancellationToken>());
        SessionCookieExpiry(response).Should().Be(clock.GetUtcNow() + SessionCookieAuthenticationHandler.CookieLifetime);
    }

    [Fact]
    public async Task A_request_inside_the_interval_authenticates_without_sliding_or_reissuing()
    {
        await AuthenticateAsync("session-a");
        clock.Advance(Interval - TimeSpan.FromMinutes(1));

        var (result, response) = await AuthenticateAsync("session-a");

        result.Succeeded.Should().BeTrue();
        await sessionStore.Received(1).RefreshSessionTtlAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        response.Headers.SetCookie.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_once_the_interval_has_passed_slides_again_from_its_own_time()
    {
        await AuthenticateAsync("session-a");
        clock.Advance(Interval);

        var (_, response) = await AuthenticateAsync("session-a");

        await sessionStore.Received(2).RefreshSessionTtlAsync("session-a", UserIdOf("session-a"), Arg.Any<CancellationToken>());
        SessionCookieExpiry(response).Should().Be(clock.GetUtcNow() + SessionCookieAuthenticationHandler.CookieLifetime);
    }

    [Fact]
    public async Task One_sessions_slide_does_not_hold_back_another()
    {
        await AuthenticateAsync("session-a");

        var (_, response) = await AuthenticateAsync("session-b");

        await sessionStore.Received(1).RefreshSessionTtlAsync("session-b", UserIdOf("session-b"), Arg.Any<CancellationToken>());
        response.Headers.SetCookie.Should().ContainSingle();
    }

    [Fact]
    public async Task A_revoked_session_is_refused_inside_the_interval()
    {
        await AuthenticateAsync("session-a");
        sessionStore.GetSessionAsync("session-a", Arg.Any<CancellationToken>()).Returns((StoredSession?)null);
        clock.Advance(TimeSpan.FromMinutes(1));

        var (result, _) = await AuthenticateAsync("session-a");

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task A_slide_that_failed_is_retried_by_the_next_request()
    {
        sessionStore.RefreshSessionTtlAsync("session-a", Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new TimeoutException("redis unavailable"), _ => Task.CompletedTask);
        var failing = () => AuthenticateAsync("session-a");
        await failing.Should().ThrowAsync<TimeoutException>();

        var (_, response) = await AuthenticateAsync("session-a");

        await sessionStore.Received(2).RefreshSessionTtlAsync("session-a", Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        response.Headers.SetCookie.Should().ContainSingle();
    }

    private void SeedSession(string sessionId)
    {
        var userId = Guid.NewGuid();
        userIds[sessionId] = userId;
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns(new UserGrants(["Administrator"], ["devices.view"]));
        sessionStore.GetSessionAsync(sessionId, Arg.Any<CancellationToken>()).Returns(new StoredSession(
            userId,
            new CurrentUserResponse(userId, sessionId, sessionId, null, false, ["Administrator"], ["devices.view"]),
            clock.GetUtcNow()));
    }

    private Guid UserIdOf(string sessionId) => userIds[sessionId];

    private async Task<(AuthenticateResult Result, HttpResponse Response)> AuthenticateAsync(string sessionId)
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
            Substitute.For<Reeve.Application.Authentication.IOidcRefreshLease>(),
            Substitute.For<Reeve.Application.Configuration.IOidcSettingsReader>(),
            Substitute.For<IOidcBackchannelClient>(),
            unusedDbContext,
            throttle,
            new OidcRoleSyncGate(Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>()),
            grantSource);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={sessionId}";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)),
            httpContext);

        return (await handler.AuthenticateAsync(), httpContext.Response);
    }

    private static DateTimeOffset SessionCookieExpiry(HttpResponse response)
    {
        var header = response.Headers.SetCookie.Should().ContainSingle().Subject!;
        var cookie = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(header);
        cookie.Name.Value.Should().Be(SessionCookieDefaults.CookieName);
        return cookie.Expires!.Value;
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
