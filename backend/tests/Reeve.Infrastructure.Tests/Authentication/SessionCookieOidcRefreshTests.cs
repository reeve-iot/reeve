using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SessionCookieOidcRefreshTests : IDisposable
{
    private const string SessionId = "session-oidc-1";

    private readonly ISessionStore sessionStore = Substitute.For<ISessionStore>();
    private readonly IOidcRefreshLease lease = Substitute.For<IOidcRefreshLease>();
    private readonly IOidcSettingsReader settings = Substitute.For<IOidcSettingsReader>();
    private readonly IUserGrantSource grants = Substitute.For<IUserGrantSource>();
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly ReeveDbContext unusedDbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused.invalid").Options);
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid providerId = Guid.NewGuid();
    private readonly StoredSession expired;

    public SessionCookieOidcRefreshTests()
    {
        var user = new CurrentUserResponse(userId, "taylor", "Taylor", null, false, ["Household Member"], ["devices.view"]);
        expired = new StoredSession(
            userId, user, DateTimeOffset.UtcNow.AddDays(-2), providerId, "refresh-token", DateTimeOffset.UtcNow.AddHours(-1));
        settings.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OidcConfig(true, false,
        [
            new OidcProviderConfig(providerId, "Authentik", "https://idp/", "https://idp/m", "https://idp/a", "https://idp/t",
                "client", "secret", "openid", "/cb", false, UseIdpRoles: true, "roles", false, false),
        ]));
        grants.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns(new UserGrants(["Household Member"], ["devices.view"]));
    }

    public void Dispose()
    {
        cache.Dispose();
        unusedDbContext.Dispose();
    }

    private async Task<(AuthenticateResult Result, DefaultHttpContext Context, SessionCookieAuthenticationHandler Handler)> AuthenticateAsync()
    {
        var options = new SessionCookieAuthenticationOptions();
        var monitor = Substitute.For<IOptionsMonitor<SessionCookieAuthenticationOptions>>();
        monitor.Get(Arg.Any<string>()).Returns(options);
        monitor.CurrentValue.Returns(options);
        var handler = new SessionCookieAuthenticationHandler(
            monitor, NullLoggerFactory.Instance, UrlEncoder.Default, sessionStore, lease, settings,
            Substitute.For<IOidcBackchannelClient>(), unusedDbContext,
            new SessionSlideThrottle(cache, Options.Create(new RedisOptions())),
            new OidcRoleSyncGate(Substitute.For<IFeatureConfig<OidcConfig>>()), grants);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={SessionId}";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)), context);
        return (await handler.AuthenticateAsync(), context, handler);
    }

    [Fact]
    public async Task A_session_that_vanished_during_the_refresh_is_refused_with_an_ordinary_challenge()
    {
        sessionStore.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns(expired, (StoredSession?)null);
        lease.TryTakeAsync(SessionId, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(OidcRefreshLeaseOutcome.Taken);

        var (result, context, handler) = await AuthenticateAsync();
        await handler.ChallengeAsync(new AuthenticationProperties());

        result.Succeeded.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task A_session_whose_refresh_cannot_be_attempted_is_refused_with_a_retry_later_answer()
    {
        sessionStore.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns(expired);
        lease.TryTakeAsync(SessionId, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(OidcRefreshLeaseOutcome.Refused);

        var (result, context, handler) = await AuthenticateAsync();
        await handler.ChallengeAsync(new AuthenticationProperties());

        result.Succeeded.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_session_a_peer_replica_already_refreshed_is_served_from_the_peers_result()
    {
        var synced = expired with { IdpAccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1), LastOidcRoleSyncAt = DateTimeOffset.UtcNow };
        sessionStore.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns(expired, synced);
        lease.TryTakeAsync(SessionId, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(OidcRefreshLeaseOutcome.Held);

        var (result, _, _) = await AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
    }
}
