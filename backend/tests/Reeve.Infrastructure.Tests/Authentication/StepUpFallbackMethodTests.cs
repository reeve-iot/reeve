using System.Security.Cryptography;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Bootstrap;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Automations;
using Xunit;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class StepUpFallbackMethodTests
{
    [Fact]
    public async Task An_account_with_no_second_factor_is_offered_its_password()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndNoSecondFactorAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        challenge.AvailableMethods.Should().Contain("password");
    }

    [Fact]
    public async Task An_account_with_no_second_factor_and_no_password_is_offered_its_provider()
    {
        await using var f = await StepUpFallbackFixture.WithLiveProviderLinkAndNoSecondFactorAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        challenge.AvailableMethods.Should().Contain("provider");
    }

    [Fact]
    public async Task A_dead_provider_link_is_not_offered()
    {
        await using var f = await StepUpFallbackFixture.WithDeadProviderLinkAndNoSecondFactorAsync();
        (await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier))
            .AvailableMethods.Should().BeEmpty();
    }

    [Fact]
    public async Task A_provider_whose_endpoint_says_prompt_none_is_still_offered()
    {
        await using var f = await StepUpFallbackFixture.WithLiveProviderLinkAndNoSecondFactorAsync(
            authorizationEndpoint: "https://idp.example/authorize?prompt=none");
        (await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier))
            .AvailableMethods.Should().Contain("provider");
    }

    [Fact]
    public async Task An_account_that_HAS_a_second_factor_is_never_offered_its_password()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndConfirmedTotpAsync();
        (await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier))
            .AvailableMethods.Should().BeEquivalentTo(["totp"]);
    }

    [Fact]
    public async Task An_account_that_OWNS_a_passkey_this_host_cannot_verify_still_HAS_a_second_factor()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndUnverifiablePasskeyAsync("hunter2-long-enough");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().BeEmpty();
        (await f.Sut.VerifyPasswordAsync(f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "hunter2-long-enough"))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_account_with_unused_backup_codes_and_no_confirmed_factor_is_still_offered_its_password()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndAbandonedTotpEnrollmentAsync("hunter2-long-enough");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().BeEquivalentTo(["backup_code", "password"]);

        var token = await f.Sut.VerifyPasswordAsync(
            f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "hunter2-long-enough");
        token.Should().NotBeNull();
        f.Sut.TryPeek(token!, f.UserId, StepUpPurpose.AddFactor).Should().BeTrue();
    }

    [Fact]
    public async Task A_password_answer_is_refused_when_a_second_factor_exists_even_if_the_client_sends_one()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndConfirmedTotpAsync("hunter2-long-enough");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        var token = await f.Sut.VerifyPasswordAsync(
            f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "hunter2-long-enough");
        token.Should().BeNull();
    }

    [Fact]
    public async Task A_correct_password_on_a_factorless_account_mints_the_token()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndNoSecondFactorAsync("hunter2-long-enough");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        var token = await f.Sut.VerifyPasswordAsync(
            f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "hunter2-long-enough");
        token.Should().NotBeNull();
        f.Sut.TryPeek(token!, f.UserId, StepUpPurpose.AddFactor).Should().BeTrue();
    }

    [Fact]
    public async Task Of_two_passwords_answering_one_challenge_at_once_only_one_mints()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndNoSecondFactorAsync("hunter2-long-enough");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        string? rivalToken = null;
        var racing = new RivalBeforeConsume(f.ChallengeStore, async () =>
            rivalToken = await f.Sut.VerifyPasswordAsync(f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "hunter2-long-enough"));

        var minted = await f.SutOver(racing).VerifyPasswordAsync(
            f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "hunter2-long-enough");

        rivalToken.Should().NotBeNull();
        minted.Should().BeNull("the rival already turned the challenge into a step-up token");
    }

    [Fact]
    public async Task A_wrong_password_mints_nothing()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndNoSecondFactorAsync("hunter2-long-enough");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        (await f.Sut.VerifyPasswordAsync(f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "wrong"))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_password_answer_on_an_account_with_no_password_fails_exactly_like_a_wrong_one()
    {
        await using var f = await StepUpFallbackFixture.WithLiveProviderLinkAndNoSecondFactorAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);
        (await f.Sut.VerifyPasswordAsync(f.UserId, challenge.ChallengeToken, StepUpFallbackFixture.Verifier, "anything"))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_account_whose_provider_endpoint_pins_a_prompt_IS_offered_its_provider()
    {
        await using var f = await StepUpFallbackFixture.WithLiveProviderLinkAndNoSecondFactorAsync(
            authorizationEndpoint: "https://idp.example/authorize?prompt=consent");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().Contain("provider");
        challenge.NoMethodsReason.Should().BeNull();
    }

    [Fact]
    public async Task An_account_whose_provider_endpoint_pins_a_max_age_IS_offered_its_provider()
    {
        await using var f = await StepUpFallbackFixture.WithLiveProviderLinkAndNoSecondFactorAsync(
            authorizationEndpoint: "https://idp.example/authorize?max_age=3600");
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().Contain("provider");
        challenge.NoMethodsReason.Should().BeNull();
    }

    [Fact]
    public async Task An_empty_list_with_no_link_at_all_says_the_account_has_nothing()
    {
        await using var f = await StepUpFallbackFixture.WithNoSignInMethodAtAllAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().BeEmpty();
        challenge.NoMethodsReason.Should().Be(StepUpNoMethodsReason.NoSignInMethod);
    }

    [Fact]
    public async Task A_dead_provider_link_reports_no_way_in_rather_than_a_broken_factor()
    {
        await using var f = await StepUpFallbackFixture.WithDeadProviderLinkAndNoSecondFactorAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().BeEmpty();
        challenge.NoMethodsReason.Should().Be(StepUpNoMethodsReason.NoSignInMethod);
    }

    [Fact]
    public async Task A_non_empty_list_carries_no_reason()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndNoSecondFactorAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().Contain("password");
        challenge.NoMethodsReason.Should().BeNull();
    }

    [Fact]
    public async Task An_account_owning_a_passkey_this_host_cannot_verify_says_the_HOST_is_the_problem()
    {
        await using var f = await StepUpFallbackFixture.WithPasswordAndUnverifiablePasskeyAsync();
        var challenge = await f.Sut.BeginAsync(f.UserId, StepUpPurpose.AddFactor, StepUpFallbackFixture.Verifier);

        challenge.AvailableMethods.Should().BeEmpty();
        challenge.NoMethodsReason.Should().Be(StepUpNoMethodsReason.FactorNotVerifiableHere);
    }

    private enum ProviderArrangement
    {
        None,

        Dead,

        Live,
    }

    private sealed class StepUpFallbackFixture : IAsyncDisposable
    {
        private const string LiveIssuer = "https://idp.example";

        private const string DeadIssuer = "https://gone.example";

        private readonly ReeveDbContext dbContext;
        private readonly MemoryCache cache;

        private readonly Func<ITotpChallengeStore, IStepUpService> sutOver;

        private StepUpFallbackFixture(
            ReeveDbContext dbContext,
            MemoryCache cache,
            ITotpChallengeStore challengeStore,
            Func<ITotpChallengeStore, IStepUpService> sutOver,
            Guid userId)
        {
            this.dbContext = dbContext;
            this.cache = cache;
            this.sutOver = sutOver;
            ChallengeStore = challengeStore;
            Sut = sutOver(challengeStore);
            UserId = userId;
        }

        public ITotpChallengeStore ChallengeStore { get; }

        public IStepUpService SutOver(ITotpChallengeStore challengeStore) => sutOver(challengeStore);

        public static string Verifier => "step-up-fallback-fixture-binding-verifier";

        public IStepUpService Sut { get; }

        public Guid UserId { get; }

        public static Task<StepUpFallbackFixture> WithPasswordAndNoSecondFactorAsync(string password = "hunter2-long-enough") =>
            BuildAsync(password, ProviderArrangement.None, authorizationEndpoint: null, confirmedTotp: false);

        public static Task<StepUpFallbackFixture> WithPasswordAndUnverifiablePasskeyAsync(string password = "hunter2-long-enough") =>
            BuildAsync(password, ProviderArrangement.None, authorizationEndpoint: null, confirmedTotp: false, passkeyRow: true);

        public static Task<StepUpFallbackFixture> WithLiveProviderLinkAndNoSecondFactorAsync(string? authorizationEndpoint = null) =>
            BuildAsync(password: null, ProviderArrangement.Live, authorizationEndpoint, confirmedTotp: false);

        public static Task<StepUpFallbackFixture> WithNoSignInMethodAtAllAsync() =>
            BuildAsync(password: null, ProviderArrangement.None, authorizationEndpoint: null, confirmedTotp: false);

        public static Task<StepUpFallbackFixture> WithDeadProviderLinkAndNoSecondFactorAsync() =>
            BuildAsync(password: null, ProviderArrangement.Dead, authorizationEndpoint: null, confirmedTotp: false);

        public static Task<StepUpFallbackFixture> WithPasswordAndConfirmedTotpAsync(string password = "hunter2-long-enough") =>
            BuildAsync(password, ProviderArrangement.None, authorizationEndpoint: null, confirmedTotp: true);

        public static Task<StepUpFallbackFixture> WithPasswordAndAbandonedTotpEnrollmentAsync(string password = "hunter2-long-enough") =>
            BuildAsync(password, ProviderArrangement.None, authorizationEndpoint: null, confirmedTotp: false, abandonedTotpEnrollment: true);

        public async ValueTask DisposeAsync()
        {
            cache.Dispose();
            await dbContext.DisposeAsync();
        }

        private static async Task<StepUpFallbackFixture> BuildAsync(
            string? password,
            ProviderArrangement provider,
            string? authorizationEndpoint,
            bool confirmedTotp,
            bool passkeyRow = false,
            bool abandonedTotpEnrollment = false)
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            var dbContext = new ReeveDbContext(options);

            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
            var auditWriter = Substitute.For<IAuditWriter>();
            var passwordHasher = new Pbkdf2PasswordHasher();

            var userId = Guid.NewGuid();
            dbContext.Users.Add(new User(userId, "fallback_user", "Fallback User", "fallback@test.local", UserStatus.Active, false));
            await dbContext.SaveChangesAsync();

            if (password is not null)
            {
                dbContext.LocalCredentials.Add(new LocalCredential(
                    userId, passwordHasher.HashPassword(password), false, false, clock.UtcNow, null));
            }

            if (provider is not ProviderArrangement.None)
            {
                dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                    Guid.NewGuid(),
                    userId,
                    provider is ProviderArrangement.Live ? LiveIssuer : DeadIssuer,
                    "subject-1",
                    "Test Provider",
                    clock.UtcNow));
            }

            var encryptor = new TotpSecretEncryptor(new EphemeralDataProtectionProvider());
            if (confirmedTotp)
            {
                var enrollment = UserTotpEnrollment.Create(
                    Guid.NewGuid(), userId, encryptor.Encrypt(RandomNumberGenerator.GetBytes(20)), clock.UtcNow);
                enrollment.Confirm(clock.UtcNow);
                dbContext.UserTotpEnrollments.Add(enrollment);
            }

            if (passkeyRow)
            {
                dbContext.UserWebAuthnCredentials.Add(UserWebAuthnCredential.Create(
                    id: Guid.NewGuid(),
                    userId: userId,
                    credentialId: RandomNumberGenerator.GetBytes(64),
                    publicKey: RandomNumberGenerator.GetBytes(77),
                    signCount: 0,
                    aaGuid: Guid.NewGuid(),
                    transports: ["usb"],
                    friendlyName: "Unverifiable Key",
                    attestationFormat: "none",
                    userVerified: false,
                    createdAtUtc: clock.UtcNow));
            }

            await dbContext.SaveChangesAsync();

            var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                dbContext, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

            if (provider is not ProviderArrangement.None)
            {
                await settingsStore.SaveOidcAsync(
                    new UpdateOidcSettingsRequest(true, false, [BuildProvider(
                        provider is ProviderArrangement.Live ? LiveIssuer : "https://other.example",
                        authorizationEndpoint)]),
                    clock.UtcNow);
            }

            var backupCodeService = new BackupCodeService(dbContext, clock, DeploymentCapabilities.All);

            var cache = new MemoryCache(new MemoryCacheOptions());
            var challengeStore = new InMemoryTotpChallengeStore(cache);
            var tokenStore = new InMemoryStepUpTokenStore(clock);

            var webAuthnService = Substitute.For<IWebAuthnService>();
            webAuthnService.HasActiveCredentialsAsync(userId, Arg.Any<CancellationToken>()).Returns(false);

            var totpService = new TotpService(
                dbContext,
                encryptor,
                challengeStore,
                passwordHasher,
                clock,
                auditWriter,
                backupCodeService,
                webAuthnService,
                DeploymentCapabilities.All,
                LoginAttemptGates.InMemory(clock),
                NullLogger<TotpService>.Instance);

            if (abandonedTotpEnrollment)
            {
                await totpService.BeginEnrollmentAsync(userId);
            }

            var authService = BuildAuthService(
                dbContext, passwordHasher, clock, settingsStore, totpService, webAuthnService, backupCodeService);

            IStepUpService SutOver(ITotpChallengeStore store) => new StepUpService(
                store,
                tokenStore,
                totpService,
                backupCodeService,
                webAuthnService,
                auditWriter,
                new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore)),
                new PasswordVerifier(dbContext, passwordHasher),
                authService);

            return new StepUpFallbackFixture(dbContext, cache, challengeStore, SutOver, userId);
        }

        private static OidcProviderConfigurationRequest BuildProvider(string issuer, string? authorizationEndpoint) =>
            new(
                Id: Guid.NewGuid(),
                Name: "Live Provider",
                Issuer: issuer,
                MetadataAddress: null,
                AuthorizationEndpoint: authorizationEndpoint ?? $"{issuer}/authorize",
                TokenEndpoint: $"{issuer}/token",
                ClientId: "reeve",
                ClientSecret: "client-secret",
                Scope: "openid profile email",
                CallbackPath: "/oidc/callback",
                AutoProvisionUsers: false,
                UseIdpRoles: false,
                RolesClaimName: null);

        private static IAuthService BuildAuthService(
            ReeveDbContext dbContext,
            IPasswordHasher passwordHasher,
            ISystemClock clock,
            IntegrationSettingsStore settingsStore,
            ITotpService totpService,
            IWebAuthnService webAuthnService,
            IBackupCodeService backupCodeService)
        {
            var jwtOptions = Options.Create(new JwtOptions
            {
                Issuer = "Reeve.Tests",
                Audience = "Reeve.Tests.Clients",
                SigningKey = "test-signing-key-change-before-production-1234567890",
                AccessTokenLifetimeMinutes = 15,
                RefreshTokenLifetimeDays = 30,
                BootstrapChangeTokenLifetimeMinutes = 10
            });

            return new AuthService(
                dbContext,
                passwordHasher,
                new PasswordPolicyValidator(),
                new JwtTokenService(jwtOptions),
                clock,
                new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore),
                jwtOptions,
                Options.Create(new OidcOptions
                {
                    StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234",
                    CallbackBaseUrl = "http://localhost:5000"
                }),
                new LoginAttemptGate(new InMemoryRateLimitStorage(clock), Options.Create(new RateLimitingStorageOptions()), Options.Create(new LoginLockoutOptions()), NullLogger<LoginAttemptGate>.Instance),
                Options.Create(new ClientFeaturesOptions()),
                Substitute.For<IOidcBackchannelClient>(),
                TestDomainMetrics.Create(),
                totpService,
                webAuthnService,
                backupCodeService,
                new SafeModeState(false, null),
                new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock),
                new InMemoryOidcHandoffStore(clock),
                Options.Create(new BabyMonitorOptions()),
                Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, DeploymentCapabilities.All);
        }
    }
}
