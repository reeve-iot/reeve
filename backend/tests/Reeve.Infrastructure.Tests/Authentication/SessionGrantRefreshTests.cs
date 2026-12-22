using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Authorization.Reconciling;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SessionGrantRefreshTests
{
    private const string SessionId = "session-a";

    private readonly ISessionStore sessionStore = Substitute.For<ISessionStore>();
    private readonly IUserGrantSource grantSource = Substitute.For<IUserGrantSource>();
    private readonly IConfigView<AccessState> access = Substitute.For<IConfigView<AccessState>>();
    private readonly IOidcSessionRefresh oidcRefresh = Substitute.For<IOidcSessionRefresh>();
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid userId = Guid.NewGuid();

    public SessionGrantRefreshTests()
    {
        SessionIs(provider: null, lastSync: null);
    }

    [Fact]
    public async Task A_right_withdrawn_in_the_snapshot_is_gone_on_the_next_request()
    {
        SnapshotGrants("devices.view", "scenes.control");
        PermissionsOf(await AuthenticateAsync()).Should().BeEquivalentTo("devices.view", "scenes.control");

        SnapshotGrants("devices.view");

        PermissionsOf(await AuthenticateAsync()).Should().BeEquivalentTo("devices.view");
        await grantSource.DidNotReceive().ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_principal_names_the_user_and_the_session()
    {
        SnapshotGrants("devices.view");

        var principal = await AuthenticateAsync();

        principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be(userId.ToString());
        principal.Identity!.Name.Should().Be("taylor");
        principal.FindFirstValue(AuthenticationConstants.SessionIdClaim).Should().Be(SessionId);
        principal.FindFirstValue(AuthenticationConstants.TokenTypeClaim).Should().Be(AuthenticationConstants.AccessTokenType);
    }

    [Fact]
    public async Task A_user_the_snapshot_does_not_know_yet_gets_the_rights_the_database_holds()
    {
        SnapshotGrantsNothing();
        DatabaseGrants("devices.view");

        PermissionsOf(await AuthenticateAsync()).Should().BeEquivalentTo("devices.view");
    }

    [Fact]
    public async Task A_replica_without_a_snapshot_reads_the_rights_from_the_database()
    {
        access.TryGet().Returns((AccessState?)null);
        DatabaseGrants("home.manage");

        PermissionsOf(await AuthenticateAsync()).Should().BeEquivalentTo("home.manage");
    }

    [Fact]
    public async Task A_user_who_can_no_longer_sign_in_has_the_session_refused_and_removed()
    {
        SnapshotGrantsNothing();
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns((UserGrants?)null);

        (await TryAuthenticateAsync()).Succeeded.Should().BeFalse();

        await sessionStore.Received(1).DeleteSessionAsync(SessionId, userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_database_that_is_away_fails_the_request_of_an_unknown_user_and_keeps_the_session()
    {
        SnapshotGrantsNothing();
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused)));

        var act = TryAuthenticateAsync;

        await act.Should().ThrowAsync<NpgsqlException>();
        await sessionStore.DidNotReceive().DeleteSessionAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_provider_session_synced_more_than_five_minutes_ago_asks_for_a_refresh_and_goes_on()
    {
        SnapshotGrants("devices.view");
        SessionIs(Guid.NewGuid(), clock.GetUtcNow() - TimeSpan.FromMinutes(6));

        PermissionsOf(await AuthenticateAsync()).Should().BeEquivalentTo("devices.view");

        oidcRefresh.Received(1).Request(SessionKeys.Of(SessionId));
    }

    [Fact]
    public async Task A_provider_session_that_never_synced_counts_from_its_sign_in()
    {
        SnapshotGrants("devices.view");
        SessionIs(Guid.NewGuid(), lastSync: null);
        await AuthenticateAsync();
        oidcRefresh.DidNotReceive().Request(Arg.Any<string>());

        clock.Advance(TimeSpan.FromMinutes(6));
        await AuthenticateAsync();

        oidcRefresh.Received(1).Request(SessionKeys.Of(SessionId));
    }

    [Fact]
    public async Task A_session_that_needs_no_refresh_asks_for_none()
    {
        SnapshotGrants("devices.view");
        clock.Advance(TimeSpan.FromMinutes(6));
        await AuthenticateAsync();
        SessionIs(Guid.NewGuid(), clock.GetUtcNow() - TimeSpan.FromMinutes(4));
        await AuthenticateAsync();

        oidcRefresh.DidNotReceive().Request(Arg.Any<string>());
    }

    private void SessionIs(Guid? provider, DateTimeOffset? lastSync)
    {
        var now = clock.GetUtcNow();
        sessionStore.GetSessionAsync(SessionId, Arg.Any<CancellationToken>())
            .Returns(new StoredSession(userId, "taylor", now, now + TimeSpan.FromDays(30), provider, lastSync));
    }

    private void SnapshotGrants(params string[] codes) =>
        access.TryGet().Returns(AccessState.Build(
            new AccessRows([(userId, UserStatus.Active)], [.. codes.Select(code => (userId, code))], [], [], []), 1));

    private void SnapshotGrantsNothing() => access.TryGet().Returns(AccessState.Build(new AccessRows([], [], [], [], []), 1));

    private void DatabaseGrants(params string[] permissions) =>
        grantSource.ReadAsync(userId, Arg.Any<CancellationToken>()).Returns(new UserGrants([], permissions));

    private static string[] PermissionsOf(ClaimsPrincipal principal) =>
        principal.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value).ToArray();

    private async Task<ClaimsPrincipal> AuthenticateAsync()
    {
        var result = await TryAuthenticateAsync();
        result.Succeeded.Should().BeTrue();
        return result.Principal!;
    }

    private async Task<AuthenticateResult> TryAuthenticateAsync()
    {
        var options = new SessionCookieAuthenticationOptions { TimeProvider = clock };
        var optionsMonitor = Substitute.For<IOptionsMonitor<SessionCookieAuthenticationOptions>>();
        optionsMonitor.Get(Arg.Any<string>()).Returns(options);

        var handler = new SessionCookieAuthenticationHandler(
            optionsMonitor, NullLoggerFactory.Instance, UrlEncoder.Default, sessionStore,
            Options.Create(new SessionOptions()), access, grantSource, oidcRefresh);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={SessionId}";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)), context);

        return await handler.AuthenticateAsync();
    }
}
