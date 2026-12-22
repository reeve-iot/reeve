using System.Collections.Concurrent;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Hosting;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.OidcRefresh;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class OidcSessionRefreshGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SyncIsDue = SessionCookieAuthenticationHandler.OidcRoleSyncTtl + TimeSpan.FromSeconds(1);
    private static readonly Guid UserId = Guid.NewGuid();

    private readonly string database = $"oidc-refresh-{Guid.NewGuid():N}";
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly SemaphoreSlim ended = new(0);
    private readonly FakeProvider provider = new();
    private readonly SessionTokenProtector protector = new(TestDbContextFactory.DataProtectionProvider);
    private ReeveDbContext db = null!;
    private BackendTestCluster cluster = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync(database);
        await db.SeedUserAsync(UserId);
        db.UserRoles.Add(new UserRole(UserId, SeedIds.AdministratorRoleId, clock.GetUtcNow()));
        await db.SaveChangesAsync(Token);
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup { Services = AddReplica, Silo = SignalEveryEnd, Clock = clock });
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await db.DisposeAsync();
        ended.Dispose();
    }

    [Fact]
    public async Task Ten_requests_at_once_on_two_replicas_spend_the_refresh_token_once_and_store_its_successor()
    {
        var key = SessionKeys.Of(await SignInAsync());
        clock.Advance(SyncIsDue);

        Parallel.For(0, 10, request => Request(key, replica: request % 2));
        await RefreshesEndAsync(10);

        provider.Spent.Should().Equal("first-token");
        var row = await RowAsync();
        protector.Unprotect(row!.IdpRefreshTokenProtected!).Should().Be("first-token+");
        row.IdpAccessTokenExpiresAt.Should().Be(clock.GetUtcNow() + FakeProvider.AccessTokenLifetime);
        row.LastOidcRoleSyncAt.Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public async Task The_next_sync_waits_five_minutes_and_spends_the_stored_successor()
    {
        var key = SessionKeys.Of(await SignInAsync());
        await RefreshAsync(key);
        provider.Spent.Should().BeEmpty("the sign-in itself was a sync");

        clock.Advance(SyncIsDue);
        await RefreshAsync(key);
        await RefreshAsync(key);
        clock.Advance(SyncIsDue);
        await RefreshAsync(key);

        provider.Spent.Should().Equal("first-token", "first-token+");
    }

    [Fact]
    public async Task A_role_removed_at_the_provider_is_removed_in_the_database()
    {
        var key = SessionKeys.Of(await SignInAsync());
        provider.Roles = [];
        clock.Advance(SyncIsDue);

        await RefreshAsync(key);

        (await RolesAsync()).Should().Equal(SeedIds.HouseholdMemberRoleId);
    }

    [Fact]
    public async Task A_refused_token_deletes_the_session_and_every_replica_drops_its_copy()
    {
        var sessionId = await SignInAsync();
        foreach (var silo in cluster.Silos)
        {
            (await StoreOf(silo).GetSessionAsync(sessionId, Token)).Should().NotBeNull();
        }

        provider.Answer = (_, _) => throw new OidcRefreshTokenRejectedException("invalid_grant");
        clock.Advance(SyncIsDue);

        await RefreshAsync(SessionKeys.Of(sessionId));

        (await RowAsync()).Should().BeNull();
        await Spin.UntilAsync(
            () => cluster.Silos.All(silo => StoreOf(silo).CopyCount == 0), Generous, "a replica kept its copy of the ended session");
    }

    [Fact]
    public async Task A_refusal_of_a_token_that_was_replaced_meanwhile_keeps_the_session()
    {
        var key = SessionKeys.Of(await SignInAsync());
        provider.Answer = async (_, _) =>
        {
            await db.UserSessions.ExecuteUpdateAsync(
                row => row.SetProperty(session => session.IdpRefreshTokenProtected, protector.Protect("newer-token")), Token);
            throw new OidcRefreshTokenRejectedException("invalid_grant");
        };
        clock.Advance(SyncIsDue);

        await RefreshAsync(key);

        protector.Unprotect((await RowAsync())!.IdpRefreshTokenProtected!).Should().Be("newer-token");
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_keeps_the_session_and_is_asked_again_after_a_minute()
    {
        var key = SessionKeys.Of(await SignInAsync());
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Answer = async (_, cancelled) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancelled);
            throw new InvalidOperationException("The wait ends only by its cancellation.");
        };
        clock.Advance(SyncIsDue);

        Request(key);
        await asked.Task.WaitAsync(Generous, Token);
        clock.Advance(OidcSessionRefreshGrain.ProviderTimeout);
        await RefreshesEndAsync(1);

        protector.Unprotect((await RowAsync())!.IdpRefreshTokenProtected!).Should().Be("first-token");
        provider.Answer = FakeProvider.Rotate;
        await RefreshAsync(key);
        provider.Spent.Should().HaveCount(1);

        clock.Advance(OidcSessionRefreshGrain.RetryDelay);
        await RefreshAsync(key);
        provider.Spent.Should().Equal("first-token", "first-token");
        (await RowAsync())!.LastOidcRoleSyncAt.Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public async Task An_answer_whose_identity_token_is_refused_keeps_the_roles_and_the_rotated_token()
    {
        var key = SessionKeys.Of(await SignInAsync());
        provider.Roles = null;
        clock.Advance(SyncIsDue);

        await RefreshAsync(key);

        var row = await RowAsync();
        protector.Unprotect(row!.IdpRefreshTokenProtected!).Should().Be("first-token+");
        row.LastOidcRoleSyncAt.Should().BeNull();
        (await RolesAsync()).Should().Equal(SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task A_session_signed_out_while_the_provider_answers_stays_gone_and_changes_no_role()
    {
        var sessionId = await SignInAsync();
        provider.Roles = [];
        provider.Answer = async (spent, cancelled) =>
        {
            await StoreOf(cluster.Silos[0]).DeleteSessionAsync(sessionId, UserId, Token);
            return await FakeProvider.Rotate(spent, cancelled);
        };
        clock.Advance(SyncIsDue);

        await RefreshAsync(SessionKeys.Of(sessionId));

        (await RowAsync()).Should().BeNull();
        (await RolesAsync()).Should().Equal(SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task A_provider_that_does_not_supply_the_roles_is_not_asked()
    {
        var key = SessionKeys.Of(await SignInAsync());
        provider.UseIdpRoles = false;
        clock.Advance(SyncIsDue);

        await RefreshAsync(key);

        provider.Spent.Should().BeEmpty();
        (await RolesAsync()).Should().Equal(SeedIds.AdministratorRoleId);
    }

    private static PostgresSessionStore StoreOf(ClusterSilo silo) => silo.Main.GetRequiredService<PostgresSessionStore>();

    private void AddReplica(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(database))
            .UseTimescaleDb());
        services.AddClusterBus();
        services.AddSingleton<IHubCredentialRevocationNotifier, BusNotifier>();
        services.AddSingleton<IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<SessionTokenProtector>();
        services.AddSingleton(SessionReplicas.Settings);
        services.AddSingleton<PostgresSessionStore>();
        services.AddScoped(_ => provider.Settings());
        services.AddSingleton<IOidcBackchannelClient>(provider);
        services.AddOidcSessionRefresh();
    }

    private void SignalEveryEnd(ISiloBuilder silo) => silo.AddIncomingGrainCallFilter(async call =>
    {
        await call.Invoke();
        if (call.Grain is OidcSessionRefreshGrain)
        {
            ended.Release();
        }
    });

    private Task<string> SignInAsync() =>
        StoreOf(cluster.Silos[0]).CreateSessionAsync(
            UserId, SessionReplicas.UserFor(UserId), FakeProvider.Id, "first-token", clock.GetUtcNow(), Token);

    private void Request(string key, int replica = 0) =>
        cluster.Silos[replica].Main.GetRequiredService<IOidcSessionRefresh>().Request(key);

    private async Task RefreshAsync(string key)
    {
        Request(key);
        await RefreshesEndAsync(1);
    }

    private async Task RefreshesEndAsync(int count)
    {
        for (var index = 0; index < count; index++)
        {
            (await ended.WaitAsync(Generous, Token)).Should().BeTrue("every requested refresh ends");
        }
    }

    private Task<UserSession?> RowAsync() => db.UserSessions.AsNoTracking().SingleOrDefaultAsync(Token);

    private Task<List<Guid>> RolesAsync() =>
        db.UserRoles.AsNoTracking().Where(role => role.UserId == UserId).Select(role => role.RoleId).ToListAsync(Token);

    private sealed class FakeProvider : IOidcBackchannelClient
    {
        public static readonly Guid Id = Guid.NewGuid();
        public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);

        private readonly ConcurrentQueue<string> spent = new();

        public IReadOnlyCollection<string> Spent => spent;

        public bool UseIdpRoles { get; set; } = true;

        public IReadOnlyCollection<string>? Roles { get; set; } = ["Administrator"];

        public Func<string, CancellationToken, Task<OidcRefreshAnswer>> Answer { get; set; } = Rotate;

        public static Task<OidcRefreshAnswer> Rotate(string refreshToken, CancellationToken cancellationToken) =>
            Task.FromResult(new OidcRefreshAnswer("id-token", refreshToken + "+", (int)AccessTokenLifetime.TotalSeconds));

        public IOidcSettingsReader Settings()
        {
            var settings = Substitute.For<IOidcSettingsReader>();
            settings.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OidcConfig(true, false,
            [
                new OidcProviderConfig(
                    Id, "IdP", "https://idp.example", "https://idp.example/metadata", "https://idp.example/auth", "https://idp.example/token",
                    "client", null, "openid", "/callback", false, UseIdpRoles, "roles", false, false),
            ]));
            return settings;
        }

        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default)
        {
            spent.Enqueue(request.RefreshToken);
            return Answer(request.RefreshToken, cancellationToken);
        }

        public Task<OidcExchangeResult> ValidateRefreshAsync(
            OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default) =>
            Roles is { } roles
                ? Task.FromResult(new OidcExchangeResult(
                    new OidcAuthenticatedUser("subject", null, false, null, null, request.ProviderName, roles), answer.RefreshToken, null))
                : throw new InvalidOidcCallbackException("The identity provider's ID token could not be validated.");
    }
}
