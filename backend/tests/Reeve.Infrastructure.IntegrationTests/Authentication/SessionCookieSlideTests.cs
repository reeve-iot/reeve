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
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class SessionCookieSlideTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private const int IntervalMinutes = 60;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan TtlTolerance = TimeSpan.FromMinutes(1);

    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly ManualClock clock = new(DateTimeOffset.UtcNow);
    private readonly ReeveDbContext unusedDbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused.invalid").Options);

    private IConnectionMultiplexer multiplexer = null!;
    private RedisSessionStore store = null!;
    private SessionSlideThrottle throttle = null!;

    public async ValueTask InitializeAsync()
    {
        multiplexer = await redisFixture.ConnectAsync();
        var options = Options.Create(new RedisOptions
        {
            SessionLifetimeDays = (int)Lifetime.TotalDays,
            SessionSlideIntervalMinutes = IntervalMinutes,
        });
        store = new RedisSessionStore(multiplexer, options, Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>());
        throttle = new SessionSlideThrottle(cache, options);
    }

    public ValueTask DisposeAsync()
    {
        multiplexer.Dispose();
        cache.Dispose();
        unusedDbContext.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_revoked_session_is_refused_inside_the_slide_window()
    {
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId));
        (await AuthenticateAsync(sessionId)).Succeeded.Should().BeTrue();

        await store.DeleteSessionAsync(sessionId, userId);
        clock.Advance(TimeSpan.FromMinutes(1));

        (await AuthenticateAsync(sessionId)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task A_sign_out_everywhere_is_refused_inside_the_slide_window()
    {
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId));
        (await AuthenticateAsync(sessionId)).Succeeded.Should().BeTrue();

        await store.DeleteAllUserSessionsAsync(userId);
        clock.Advance(TimeSpan.FromMinutes(1));

        (await AuthenticateAsync(sessionId)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task The_ttls_are_not_slid_again_inside_the_window_and_are_once_it_passes()
    {
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId));
        await AuthenticateAsync(sessionId);
        var db = multiplexer.GetDatabase();
        var runDown = TimeSpan.FromHours(1);
        await db.KeyExpireAsync(SessionKey(sessionId), runDown);
        await db.KeyExpireAsync(UserSessionsKey(userId), runDown);

        clock.Advance(TimeSpan.FromMinutes(IntervalMinutes - 1));
        (await AuthenticateAsync(sessionId)).Succeeded.Should().BeTrue();

        (await db.KeyTimeToLiveAsync(SessionKey(sessionId))).Should().BeLessThanOrEqualTo(runDown);
        (await db.KeyTimeToLiveAsync(UserSessionsKey(userId))).Should().BeLessThanOrEqualTo(runDown);

        clock.Advance(TimeSpan.FromMinutes(1));
        (await AuthenticateAsync(sessionId)).Succeeded.Should().BeTrue();

        (await db.KeyTimeToLiveAsync(SessionKey(sessionId))).Should().BeCloseTo(Lifetime, TtlTolerance);
        (await db.KeyTimeToLiveAsync(UserSessionsKey(userId))).Should().BeCloseTo(Lifetime, TtlTolerance);
    }

    [Fact]
    public async Task Replacing_the_user_of_a_live_session_keeps_its_expiry_and_never_revives_a_revoked_one()
    {
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId));
        var db = multiplexer.GetDatabase();
        var runDown = TimeSpan.FromHours(1);
        await db.KeyExpireAsync(SessionKey(sessionId), runDown);

        (await store.ReplaceSessionUserAsync(sessionId, UserFor(userId) with { Permissions = ["scenes.control"] })).Should().BeTrue();

        (await store.GetSessionAsync(sessionId))!.User.Permissions.Should().BeEquivalentTo("scenes.control");
        (await db.KeyTimeToLiveAsync(SessionKey(sessionId))).Should().BeLessThanOrEqualTo(runDown);

        await store.DeleteSessionAsync(sessionId, userId);
        (await store.ReplaceSessionUserAsync(sessionId, UserFor(userId))).Should().BeFalse();
        (await store.GetSessionAsync(sessionId)).Should().BeNull();
    }

    private async Task<AuthenticateResult> AuthenticateAsync(string sessionId)
    {
        var options = new SessionCookieAuthenticationOptions { TimeProvider = clock };
        var optionsMonitor = Substitute.For<IOptionsMonitor<SessionCookieAuthenticationOptions>>();
        optionsMonitor.Get(Arg.Any<string>()).Returns(options);
        optionsMonitor.CurrentValue.Returns(options);

        var handler = new SessionCookieAuthenticationHandler(
            optionsMonitor,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            store,
            Substitute.For<Reeve.Application.Authentication.IOidcRefreshLease>(),
            Substitute.For<Reeve.Application.Configuration.IOidcSettingsReader>(),
            Substitute.For<IOidcBackchannelClient>(),
            unusedDbContext,
            throttle,
            new OidcRoleSyncGate(Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>()),
            GrantSource());

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={sessionId}";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)),
            httpContext);

        return await handler.AuthenticateAsync();
    }

    private static IUserGrantSource GrantSource()
    {
        var source = Substitute.For<IUserGrantSource>();
        source.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new UserGrants(["Administrator"], ["devices.view"]));
        return source;
    }

    private static CurrentUserResponse UserFor(Guid userId) =>
        new(userId, "slide-user", "Slide User", null, false, ["Administrator"], ["devices.view"]);

    private static string SessionKey(string sessionId) => $"reeve:session:{sessionId}";

    private static string UserSessionsKey(Guid userId) => $"reeve:user:{userId}:sessions";

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
