using System.Data;
using System.Data.Common;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SessionCookieOidcRoleSyncTests
{
    private const string AdministratorRole = "Administrator";
    private const string HouseholdMemberRole = "Household Member";

    [Fact]
    public async Task A_refresh_applies_the_roles_the_identity_provider_asserted()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_applies_the_roles_the_identity_provider_asserted),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [AdministratorRole]);

        var result = await harness.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        harness.CurrentRoleIds().Should().Equal(SeedIds.AdministratorRoleId);
        RoleSyncHarness.RoleClaims(result).Should().Equal(AdministratorRole);

        var metadata = harness.RoleSyncAuditMetadata();
        metadata.GetProperty("outcome").GetString().Should().Be("applied");
        StringsOf(metadata, "rolesBefore").Should().Equal(HouseholdMemberRole);
        StringsOf(metadata, "rolesAfter").Should().Equal(AdministratorRole);
    }

    [Fact]
    public async Task A_refresh_carries_the_permissions_of_the_roles_it_applied()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_carries_the_permissions_of_the_roles_it_applied),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [AdministratorRole]);

        var result = await harness.AuthenticateAsync();

        var granted = harness.PermissionCodesOf(SeedIds.AdministratorRoleId);
        granted.Should().NotBeEmpty("the assertion below is vacuous if the seeded role grants nothing");
        RoleSyncHarness.PermissionClaims(result).Should().BeEquivalentTo(granted);

        harness.StoredSessionPermissions().Should().BeEquivalentTo(granted);
    }

    [Fact]
    public async Task A_refresh_whose_claim_is_empty_falls_back_to_household_member_and_says_so()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_whose_claim_is_empty_falls_back_to_household_member_and_says_so),
            seededRoleId: SeedIds.AdministratorRoleId,
            idpRoles: [],
            rolesClaimName: "reeve_roles");

        await harness.AuthenticateAsync();

        harness.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);

        var metadata = harness.RoleSyncAuditMetadata();
        metadata.GetProperty("outcome").GetString().Should().Be("claim_empty");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(0);
        metadata.GetProperty("rolesClaimName").GetString().Should().Be("reeve_roles");
        StringsOf(metadata, "rolesBefore").Should().Equal(AdministratorRole);
        StringsOf(metadata, "rolesAfter").Should().Equal(HouseholdMemberRole);
    }

    [Fact]
    public async Task A_refresh_distinguishes_an_unmatched_claim_from_an_empty_one()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_distinguishes_an_unmatched_claim_from_an_empty_one),
            seededRoleId: SeedIds.AdministratorRoleId,
            idpRoles: ["warehouse-staff", "offline_access"]);

        await harness.AuthenticateAsync();

        harness.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);

        var metadata = harness.RoleSyncAuditMetadata();
        metadata.GetProperty("outcome").GetString().Should().Be("no_match");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(2);
        StringsOf(metadata, "claimValues").Should().Equal("warehouse-staff", "offline_access");
    }

    [Fact]
    public async Task A_refresh_keeps_Administrator_and_its_permissions_on_the_built_in_administrator()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_keeps_Administrator_and_its_permissions_on_the_built_in_administrator),
            seededRoleId: SeedIds.AdministratorRoleId,
            idpRoles: [],
            rolesClaimName: "reeve_roles",
            builtInAdministrator: true);

        var result = await harness.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        harness.CurrentRoleIds().Should().Contain(SeedIds.AdministratorRoleId);
        harness.StoredSessionPermissions().Should().Contain(harness.PermissionCodesOf(SeedIds.AdministratorRoleId));
        harness.RoleSyncAuditMetadata().GetProperty("builtInAdministratorKept").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_refresh_that_changes_nothing_writes_no_audit_entry()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_that_changes_nothing_writes_no_audit_entry),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: ["UnknownRole"]);

        await harness.AuthenticateAsync();

        harness.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);
        harness.RoleSyncAuditEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task The_audit_entry_lands_in_the_same_save_as_the_role_change()
    {
        var saves = new SaveChangesRecorder();
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(The_audit_entry_lands_in_the_same_save_as_the_role_change),
            seededRoleId: SeedIds.AdministratorRoleId,
            idpRoles: [],
            interceptors: [saves]);

        await harness.AuthenticateAsync();

        saves.Batches.Should().ContainSingle(batch =>
            batch.Contains(nameof(UserRole)) && batch.Contains(nameof(AuditEntry)),
            "the role change and the entry explaining it must commit or roll back together");
    }

    [Fact]
    public async Task An_identity_provider_outage_refuses_the_request_but_keeps_the_session()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(An_identity_provider_outage_refuses_the_request_but_keeps_the_session),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [AdministratorRole]);
        harness.IdpFailsWith(new HttpRequestException("The identity provider is unreachable."));

        var result = await harness.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        harness.SessionExists.Should().BeTrue();
        harness.StoredRefreshToken.Should().Be("idp-refresh-token");
        harness.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);
    }

    [Fact]
    public async Task A_refresh_token_the_identity_provider_refuses_ends_the_session()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_refresh_token_the_identity_provider_refuses_ends_the_session),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [AdministratorRole]);
        harness.IdpFailsWith(new OidcRefreshTokenRejectedException("invalid_grant"));

        var result = await harness.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        harness.SessionExists.Should().BeFalse();
    }

    [Fact]
    public async Task An_identity_provider_outage_answers_the_browser_with_a_retry_and_not_a_sign_in()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(An_identity_provider_outage_answers_the_browser_with_a_retry_and_not_a_sign_in),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [AdministratorRole]);
        harness.IdpFailsWith(new HttpRequestException("The identity provider is unreachable."));

        var response = await harness.ChallengeOnARefusedRequestAsync();

        response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        response.Headers.RetryAfter.ToString().Should().Be("5");
        harness.SessionExists.Should().BeTrue();
    }

    [Fact]
    public async Task A_session_the_provider_ended_is_still_answered_with_a_sign_in()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_session_the_provider_ended_is_still_answered_with_a_sign_in),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [AdministratorRole]);
        harness.IdpFailsWith(new OidcRefreshTokenRejectedException("invalid_grant"));

        var response = await harness.ChallengeOnARefusedRequestAsync();

        response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task A_recent_sync_suppresses_the_next_one()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_recent_sync_suppresses_the_next_one),
            seededRoleId: SeedIds.AdministratorRoleId,
            idpRoles: [],
            lastOidcRoleSyncAt: DateTimeOffset.UtcNow - (SessionCookieAuthenticationHandler.OidcRoleSyncTtl / 2));

        var result = await harness.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        harness.CurrentRoleIds().Should().Equal(SeedIds.AdministratorRoleId);
        harness.RoleSyncAuditEntries().Should().BeEmpty();
        harness.BackchannelRefreshCount.Should().Be(0);
    }

    [Fact]
    public async Task A_session_whose_provider_does_not_sync_roles_never_reads_the_settings()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_session_whose_provider_does_not_sync_roles_never_reads_the_settings),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [],
            useIdpRoles: false);

        var roundTrips = new List<int>();
        for (var request = 0; request < 4; request++)
        {
            (await harness.AuthenticateAsync()).Succeeded.Should().BeTrue();
            roundTrips.Add(harness.LastRequestRoundTrips);
        }

        roundTrips.Should().Equal(0, 0, 0, 0);
        harness.BackchannelRefreshCount.Should().Be(0);
    }

    [Fact]
    public async Task A_recently_synced_session_authenticates_without_a_database_round_trip()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_recently_synced_session_authenticates_without_a_database_round_trip),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [],
            lastOidcRoleSyncAt: DateTimeOffset.UtcNow - (SessionCookieAuthenticationHandler.OidcRoleSyncTtl / 2));

        (await harness.AuthenticateAsync()).Succeeded.Should().BeTrue();

        harness.LastRequestRoundTrips.Should().Be(0);
        harness.BackchannelRefreshCount.Should().Be(0);
    }

    [Fact]
    public async Task A_session_without_an_idp_refresh_token_authenticates_without_a_database_round_trip()
    {
        await using var harness = await RoleSyncHarness.CreateAsync(
            nameof(A_session_without_an_idp_refresh_token_authenticates_without_a_database_round_trip),
            seededRoleId: SeedIds.HouseholdMemberRoleId,
            idpRoles: [],
            idpRefreshToken: null);

        (await harness.AuthenticateAsync()).Succeeded.Should().BeTrue();

        harness.LastRequestRoundTrips.Should().Be(0);
        harness.BackchannelRefreshCount.Should().Be(0);
    }

    private static string[] StringsOf(JsonElement metadata, string propertyName)
    {
        return metadata.GetProperty(propertyName).EnumerateArray().Select(value => value.GetString()!).ToArray();
    }

    private sealed class RoleSyncHarness : IAsyncDisposable
    {
        private const string SessionId = "session-under-test";

        private readonly ReeveDbContext dbContext;
        private readonly RecordingOidcBackchannelClient backchannel;
        private readonly InMemorySessionStore sessionStore;
        private readonly CommandCounter commands;
        private readonly OidcRoleSyncGate gate;
        private readonly PublishedOidcView oidcView = new();
        private readonly ManualClock clock = new(DateTimeOffset.UtcNow);
        private readonly Guid providerId;

        private RoleSyncHarness(
            ReeveDbContext dbContext,
            RecordingOidcBackchannelClient backchannel,
            InMemorySessionStore sessionStore,
            CommandCounter commands,
            Guid providerId,
            Guid userId)
        {
            this.dbContext = dbContext;
            this.backchannel = backchannel;
            this.sessionStore = sessionStore;
            this.commands = commands;
            this.providerId = providerId;
            gate = new OidcRoleSyncGate(oidcView);
            UserId = userId;
        }

        private Guid UserId { get; }

        public int BackchannelRefreshCount => backchannel.RefreshCount;

        public bool SessionExists => sessionStore.Exists(SessionId);

        public string? StoredRefreshToken => sessionStore.Current(SessionId).IdpRefreshToken;

        public void IdpFailsWith(Exception failure) => backchannel.Failure = failure;

        public OidcRefreshRequest? LastRefreshRequest => backchannel.LastRequest;

        public int LastRequestRoundTrips { get; private set; }

        public static async Task<RoleSyncHarness> CreateAsync(
            string databaseName,
            Guid seededRoleId,
            IReadOnlyCollection<string> idpRoles,
            string? rolesClaimName = "roles",
            DateTimeOffset? lastOidcRoleSyncAt = null,
            IEnumerable<IInterceptor>? interceptors = null,
            bool useIdpRoles = true,
            string? idpRefreshToken = "idp-refresh-token",
            bool builtInAdministrator = false)
        {
            var commands = new CommandCounter();
            var dbContext = TestDbContextFactory.Create(databaseName, interceptors: [commands, .. interceptors ?? []]);
            var providerId = Guid.NewGuid();
            var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                dbContext,
                TestDbContextFactory.DataProtectionProvider,
                NullLogger<IntegrationSettingsStore>.Instance);

            await settingsStore.SaveOidcAsync(SettingsRequest(providerId, useIdpRoles, rolesClaimName), DateTimeOffset.UtcNow);

            var user = new User(Guid.NewGuid(), "oidc-user", "OIDC User", "oidc-user@example.com", UserStatus.Active, builtInAdministrator);
            dbContext.Users.Add(user);
            dbContext.UserRoles.Add(new UserRole(user.Id, seededRoleId, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();

            var seededRoleName = dbContext.Roles.Single(role => role.Id == seededRoleId).Name;
            var sessionStore = new InMemorySessionStore();
            await sessionStore.SeedAsync(
                SessionId,
                new StoredSession(
                    user.Id,
                    new CurrentUserResponse(user.Id, user.UserName, user.DisplayName, user.Email, false, [seededRoleName], []),
                    DateTimeOffset.UtcNow,
                    providerId,
                    idpRefreshToken,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    lastOidcRoleSyncAt));

            var backchannel = new RecordingOidcBackchannelClient(new OidcAuthenticatedUser(
                "subject-123",
                user.Email,
                true,
                user.DisplayName,
                user.UserName,
                "Authentik",
                idpRoles));

            var harness = new RoleSyncHarness(dbContext, backchannel, sessionStore, commands, providerId, user.Id);
            await harness.PublishOidcGenerationAsync();
            return harness;
        }

        private async Task PublishOidcGenerationAsync()
        {
            await using var connection = new NpgsqlConnection(dbContext.Database.GetConnectionString());
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await readOnly.ExecuteNonQueryAsync();
            }

            await using var services = ReconcileTestServices.Create();
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var reconciler = new OidcReconciler(
                new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services), cache,
                new OidcSettingsResolver(TestDbContextFactory.DataProtectionProvider, NullLogger.Instance,
                    new Reeve.Infrastructure.Observability.KnownSecretRegistry()));
            var context = new ReconcileContext(OidcReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
            oidcView.Publish((OidcConfig)(await reconciler.ReconcileAsync(context, CancellationToken.None)).State);
        }

        public async Task<AuthenticateResult> AuthenticateAsync()
        {
            var (handler, _) = await StartRequestAsync();
            commands.Reset();
            var result = await handler.AuthenticateAsync();
            LastRequestRoundTrips = commands.Count;
            return result;
        }

        public async Task<HttpResponse> ChallengeOnARefusedRequestAsync()
        {
            var (handler, context) = await StartRequestAsync();
            await handler.AuthenticateAsync();
            await handler.ChallengeAsync(new AuthenticationProperties());
            return context.Response;
        }

        private IUserGrantSource EchoingGrantSource()
        {
            var source = NSubstitute.Substitute.For<IUserGrantSource>();
            source.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                var user = sessionStore.Current(SessionId).User;
                return new UserGrants(user.Roles, user.Permissions);
            });
            return source;
        }

        private async Task<(SessionCookieAuthenticationHandler Handler, DefaultHttpContext Context)> StartRequestAsync()
        {
            dbContext.ChangeTracker.Clear();
            var handler = new SessionCookieAuthenticationHandler(
                new StaticOptionsMonitor(new SessionCookieAuthenticationOptions { TimeProvider = clock }),
                NullLoggerFactory.Instance,
                UrlEncoder.Default,
                sessionStore,
                new Authentication.SharedOidcRefreshLeases().Replica(),
                oidcView,
                backchannel,
                dbContext,
                new SessionSlideThrottle(
                    new MemoryCache(new MemoryCacheOptions()),
                    Microsoft.Extensions.Options.Options.Create(new RedisOptions())),
                gate,
                EchoingGrantSource());

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}={SessionId}";
            await handler.InitializeAsync(
                new AuthenticationScheme(SessionCookieDefaults.SchemeName, null, typeof(SessionCookieAuthenticationHandler)),
                httpContext);

            return (handler, httpContext);
        }

        public void ExpireIdpTokenAndForgetTheSync()
        {
            sessionStore.Replace(SessionId, session => session with
            {
                IdpAccessTokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                LastOidcRoleSyncAt = null
            });
        }

        public void AdvanceClock(TimeSpan by) => clock.Advance(by);

        public void DuringTheNextQuery(Action action) => commands.OnNextCommand = action;

        private static UpdateOidcSettingsRequest SettingsRequest(Guid providerId, bool useIdpRoles, string? rolesClaimName)
        {
            return new UpdateOidcSettingsRequest(
                true,
                false,
                [
                    new OidcProviderConfigurationRequest(
                        providerId,
                        "Authentik",
                        "https://auth.example.com/application/o/reeve/",
                        "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                        "https://auth.example.com/application/o/authorize/",
                        "https://auth.example.com/application/o/token/",
                        "reeve-client",
                        "super-secret",
                        "openid profile email",
                        "/api/auth/oidc/callback",
                        true,
                        useIdpRoles,
                        rolesClaimName)
                ]);
        }

        public Guid[] CurrentRoleIds()
        {
            dbContext.ChangeTracker.Clear();
            return dbContext.UserRoles.Where(role => role.UserId == UserId).Select(role => role.RoleId).ToArray();
        }

        public static string[] RoleClaims(AuthenticateResult result)
        {
            return result.Principal!.FindAll(AuthenticationConstants.RolesClaim).Select(claim => claim.Value).ToArray();
        }

        public static string[] PermissionClaims(AuthenticateResult result)
        {
            return result.Principal!.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value).ToArray();
        }

        public string[] PermissionCodesOf(Guid roleId)
        {
            dbContext.ChangeTracker.Clear();
            return dbContext.RolePermissions
                .Where(mapping => mapping.RoleId == roleId)
                .Select(mapping => mapping.Permission.Code)
                .ToArray();
        }

        public string[] StoredSessionPermissions()
        {
            return sessionStore.Current(SessionId).User.Permissions.ToArray();
        }

        public List<AuditEntry> RoleSyncAuditEntries()
        {
            dbContext.ChangeTracker.Clear();
            return dbContext.AuditEntries
                .Where(entry => entry.EventType == OidcRoleSyncAudit.EventType && entry.UserId == UserId)
                .ToList();
        }

        public JsonElement RoleSyncAuditMetadata()
        {
            var entry = RoleSyncAuditEntries().Should().ContainSingle().Subject;
            entry.MetadataJson.Should().NotBeNullOrWhiteSpace();
            return JsonElement.Parse(entry.MetadataJson!);
        }

        public ValueTask DisposeAsync()
        {
            dbContext.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StaticOptionsMonitor(SessionCookieAuthenticationOptions options)
        : IOptionsMonitor<SessionCookieAuthenticationOptions>
    {
        public SessionCookieAuthenticationOptions CurrentValue => options;

        public SessionCookieAuthenticationOptions Get(string? name) => options;

        public IDisposable? OnChange(Action<SessionCookieAuthenticationOptions, string?> listener) => null;
    }

    private sealed class RecordingOidcBackchannelClient(OidcAuthenticatedUser user) : IOidcBackchannelClient
    {
        public int RefreshCount { get; private set; }

        public OidcRefreshRequest? LastRequest { get; private set; }

        public Exception? Failure { get; set; }

        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("The refresh leg never exchanges a code.");
        }

        public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            LastRequest = request;
            if (Failure is { } failure)
            {
                return Task.FromException<OidcRefreshAnswer>(failure);
            }

            return Task.FromResult(new OidcRefreshAnswer("new-id-token", "new-idp-refresh-token", 3600));
        }

        public Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new OidcExchangeResult(user, answer.RefreshToken, DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class InMemorySessionStore : ISessionStore
    {
        private readonly Dictionary<string, StoredSession> sessions = [];

        public Task SeedAsync(string sessionId, StoredSession session)
        {
            sessions[sessionId] = session;
            return Task.CompletedTask;
        }

        public StoredSession Current(string sessionId) => sessions[sessionId];

        public void Replace(string sessionId, Func<StoredSession, StoredSession> change) =>
            sessions[sessionId] = change(sessions[sessionId]);

        public Task<string> CreateSessionAsync(
            Guid userId,
            CurrentUserResponse user,
            Guid? oidcProviderId = null,
            string? idpRefreshToken = null,
            DateTimeOffset? idpAccessTokenExpiresAt = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<bool> WriteIdpRefreshAsync(
            string sessionId,
            string expectedRefreshToken,
            CurrentUserResponse user,
            string? idpRefreshToken,
            DateTimeOffset? idpAccessTokenExpiresAt,
            DateTimeOffset lastOidcRoleSyncAt,
            CancellationToken cancellationToken = default)
        {
            if (!sessions.TryGetValue(sessionId, out var existing) || existing.IdpRefreshToken != expectedRefreshToken)
            {
                return Task.FromResult(false);
            }

            sessions[sessionId] = existing with
            {
                User = user,
                IdpRefreshToken = idpRefreshToken,
                IdpAccessTokenExpiresAt = idpAccessTokenExpiresAt,
                LastOidcRoleSyncAt = lastOidcRoleSyncAt
            };
            return Task.FromResult(true);
        }

        public Task<bool> ReplaceSessionUserAsync(string sessionId, CurrentUserResponse user, CancellationToken cancellationToken = default)
        {
            if (!sessions.TryGetValue(sessionId, out var existing))
            {
                return Task.FromResult(false);
            }

            sessions[sessionId] = existing with { User = user };
            return Task.FromResult(true);
        }

        public Task<bool> ReplaceIdpRefreshTokenAsync(string sessionId, string spentToken, string rotatedToken, CancellationToken cancellationToken = default)
        {
            if (!sessions.TryGetValue(sessionId, out var existing) || existing.IdpRefreshToken != spentToken)
            {
                return Task.FromResult(false);
            }

            sessions[sessionId] = existing with { IdpRefreshToken = rotatedToken };
            return Task.FromResult(true);
        }

        public Task<bool> DeleteSessionIfRefreshTokenAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                sessions.TryGetValue(sessionId, out var existing) && existing.IdpRefreshToken == refreshToken && sessions.Remove(sessionId));
        }

        public bool Exists(string sessionId) => sessions.ContainsKey(sessionId);

        public Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(sessions.TryGetValue(sessionId, out var session) ? session : null);
        }

        public Task<SessionReadResult> GetSessionReadResultAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionReadResult(
                sessions.Where(pair => sessionIds.Contains(pair.Key, StringComparer.Ordinal))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal)));

        public Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default)
        {
            sessions.Remove(sessionId);
            return Task.CompletedTask;
        }

        public Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            sessions.Clear();
            return Task.CompletedTask;
        }

        public Task RefreshSessionTtlAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public Action? OnNextCommand { get; set; }

        public void Reset() => Count = 0;

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record();
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Record();
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Record();
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        private void Record()
        {
            Count++;
            var action = OnNextCommand;
            OnNextCommand = null;
            action?.Invoke();
        }
    }

    private sealed class PublishedOidcView : IFeatureConfig<OidcConfig>, IOidcSettingsReader
    {
        private volatile OidcConfig? state;

        public string Feature => FeatureKeys.Oidc;

        public bool IsManaged => false;

        public void Publish(OidcConfig published) => state = published;

        public OidcConfig? TryGet() => state;

        public Task<OidcConfig> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(state ?? throw new InvalidOperationException("No generation was published."));

        public void EnsureWritable()
        {
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class SaveChangesRecorder : ISaveChangesInterceptor
    {
        public List<HashSet<string>> Batches { get; } = [];

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var entries = eventData.Context!.ChangeTracker.Entries()
                .Where(entry => entry.State is Microsoft.EntityFrameworkCore.EntityState.Added
                    or Microsoft.EntityFrameworkCore.EntityState.Modified
                    or Microsoft.EntityFrameworkCore.EntityState.Deleted)
                .Select(entry => entry.Entity.GetType().Name)
                .ToHashSet();

            Batches.Add(entries);
            return ValueTask.FromResult(result);
        }
    }
}
