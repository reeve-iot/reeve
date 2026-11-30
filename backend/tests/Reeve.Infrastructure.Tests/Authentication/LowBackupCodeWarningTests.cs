using System.Security.Cryptography;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json;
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
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Automations;
using Xunit;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class LowBackupCodeWarningTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(4)]
    [InlineData(3)]
    [InlineData(1)]
    [InlineData(0)]
    public async Task The_pre_verify_challenge_response_discloses_nothing_about_the_code_count(int remaining)
    {
        await using var fixture = await LoginFixture.WithConfirmedTotpAsync(remaining);

        var response = await fixture.LoginAsync();

        response.TotpChallengeToken.Should().NotBeNullOrEmpty(
            "the arrangement must actually reach the second-factor challenge branch");
        response.Session.Should().BeNull("and no session may exist yet");
        response.LowBackupCodes.Should().BeFalse(
            "the count must not be disclosed until a second factor has been proved");
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(4, false)]
    [InlineData(3, true)]
    [InlineData(0, true)]
    public async Task The_verify_routes_read_the_same_verdict_from_the_same_place(int remaining, bool expected)
    {
        await using var fixture = await LoginFixture.WithConfirmedTotpAsync(remaining);

        (await fixture.HasLowBackupCodesAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task The_verify_routes_report_nothing_for_an_account_with_no_second_factor()
    {
        await using var fixture = await LoginFixture.WithoutSecondFactorAsync();

        var login = await fixture.LoginAsync();
        login.Session.Should().NotBeNull("the arrangement must really be a password-only account");
        login.TotpChallengeToken.Should().BeNull("and it must not reach the second-factor branch");

        (await fixture.HasLowBackupCodesAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_enrolment_that_was_never_confirmed_is_not_a_second_factor()
    {
        await using var fixture = await LoginFixture.WithAnUnconfirmedTotpEnrolmentAsync(unusedBackupCodes: 0);

        (await fixture.HasLowBackupCodesAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_account_whose_last_passkey_was_revoked_is_not_a_second_factor_either()
    {
        await using var fixture = await LoginFixture.WithARevokedPasskeyAsync(unusedBackupCodes: 0);

        (await fixture.HasLowBackupCodesAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(3, true)]
    [InlineData(0, true)]
    public async Task A_passkey_only_account_is_warned_even_where_WebAuthn_is_unconfigured(
        int remaining, bool expected)
    {
        await using var fixture = await LoginFixture.WithPasskeyRowOnAnUnconfiguredHostAsync(remaining);

        (await fixture.HasLowBackupCodesAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task A_freshly_issued_sheet_is_not_already_low()
    {
        await using var fixture = await LoginFixture.WithAFreshlyIssuedSheetAsync();

        fixture.FreshSheetSize.Should().BeGreaterThan(AuthConstants.LowBackupCodeThreshold,
            "a sheet issued at or below the warning threshold makes the warning permanent");
        (await fixture.HasLowBackupCodesAsync()).Should().BeFalse(
            "and the account that has just been handed one must not already be told it is running out");
    }

    [Fact]
    public void LowBackupCodes_reaches_the_wire_as_lowBackupCodes()
    {
        var response = new LoginClientResponse(false, false, null, null, null) { LowBackupCodes = true };

        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        json.Should().Contain("\"lowBackupCodes\":true");

        var roundTripped = JsonSerializer.Deserialize<LoginClientResponse>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        roundTripped!.LowBackupCodes.Should().BeTrue();
    }

    private sealed class LoginFixture : IAsyncDisposable
    {
        private const string UserName = "low_codes_user";
        private const string Password = "Secret!123";

        private const string Verifier = "low-backup-codes-fixture-binding-verifier";

        private readonly ReeveDbContext dbContext;
        private readonly MemoryCache cache;
        private readonly AuthService service;
        private readonly Guid userId;

        private LoginFixture(
            ReeveDbContext dbContext, MemoryCache cache, AuthService service, Guid userId, int freshSheetSize)
        {
            this.dbContext = dbContext;
            this.cache = cache;
            this.service = service;
            this.userId = userId;
            FreshSheetSize = freshSheetSize;
        }

        public int FreshSheetSize { get; }

        public Task<LoginResponse> LoginAsync() =>
            service.LoginAsync(new LoginRequest(UserName, Password) { BindingVerifier = Verifier }, clientAddress: null);

        public Task<bool> HasLowBackupCodesAsync() => service.HasLowBackupCodesAsync(userId);

        public static Task<LoginFixture> WithConfirmedTotpAsync(int unusedBackupCodes) =>
            CreateAsync(unusedBackupCodes, totpEnrolment: true);

        public static Task<LoginFixture> WithoutSecondFactorAsync() =>
            CreateAsync(unusedBackupCodes: 0);

        public static Task<LoginFixture> WithPasskeyRowOnAnUnconfiguredHostAsync(int unusedBackupCodes) =>
            CreateAsync(unusedBackupCodes, passkeyRow: true);

        public static Task<LoginFixture> WithAnUnconfirmedTotpEnrolmentAsync(int unusedBackupCodes) =>
            CreateAsync(unusedBackupCodes, totpEnrolment: true, confirmTotp: false);

        public static Task<LoginFixture> WithARevokedPasskeyAsync(int unusedBackupCodes) =>
            CreateAsync(unusedBackupCodes, passkeyRow: true, revokePasskey: true);

        public static Task<LoginFixture> WithAFreshlyIssuedSheetAsync() =>
            CreateAsync(unusedBackupCodes: null, totpEnrolment: true);

        private static async Task<LoginFixture> CreateAsync(
            int? unusedBackupCodes,
            bool totpEnrolment = false,
            bool confirmTotp = true,
            bool passkeyRow = false,
            bool revokePasskey = false)
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            var dbContext = new ReeveDbContext(options);

            var clock = new TestClock(DateTimeOffset.UtcNow);
            var passwordHasher = CheapHashing.Passwords();
            var auditWriter = Substitute.For<IAuditWriter>();

            var userId = Guid.NewGuid();
            dbContext.Users.Add(new User(userId, UserName, "Low Codes User", "low@test.local", UserStatus.Active, false));
            dbContext.LocalCredentials.Add(new LocalCredential(
                userId, passwordHasher.HashPassword(Password), false, false, clock.UtcNow, null));
            await dbContext.SaveChangesAsync();

            var encryptor = new TotpSecretEncryptor(new EphemeralDataProtectionProvider());
            var backupCodeService = CheapHashing.BackupCodes(dbContext, clock);

            if (totpEnrolment)
            {
                var enrollment = UserTotpEnrollment.Create(
                    Guid.NewGuid(), userId, encryptor.Encrypt(RandomNumberGenerator.GetBytes(20)), clock.UtcNow);
                if (confirmTotp)
                {
                    enrollment.Confirm(clock.UtcNow);
                }

                dbContext.UserTotpEnrollments.Add(enrollment);
                await dbContext.SaveChangesAsync();
            }

            if (passkeyRow)
            {
                var credential = UserWebAuthnCredential.Create(
                    id: Guid.NewGuid(),
                    userId: userId,
                    credentialId: RandomNumberGenerator.GetBytes(64),
                    publicKey: RandomNumberGenerator.GetBytes(77),
                    signCount: 0,
                    aaGuid: Guid.NewGuid(),
                    transports: ["internal"],
                    friendlyName: "Phone",
                    attestationFormat: "none",
                    userVerified: true,
                    createdAtUtc: clock.UtcNow);
                if (revokePasskey)
                {
                    credential.Revoke(clock.UtcNow);
                }

                dbContext.UserWebAuthnCredentials.Add(credential);
                await dbContext.SaveChangesAsync();
            }

            var freshSheetSize = 0;
            if (totpEnrolment || passkeyRow)
            {
                var minted = await backupCodeService.EnsureCodesAsync(userId);
                freshSheetSize = minted.Count;

                foreach (var spent in minted.Take(minted.Count - (unusedBackupCodes ?? minted.Count)))
                {
                    (await backupCodeService.TryConsumeAsync(userId, spent)).Should().BeTrue();
                }
            }

            var cache = new MemoryCache(new MemoryCacheOptions());
            var challengeStore = new InMemoryTotpChallengeStore(cache);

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

            var tokenService = new JwtTokenService(Options.Create(new JwtOptions
            {
                Issuer = "Reeve.Tests",
                Audience = "Reeve.Tests.Clients",
                SigningKey = "test-signing-key-change-before-production-1234567890",
                AccessTokenLifetimeMinutes = 15,
                RefreshTokenLifetimeDays = 30,
                BootstrapChangeTokenLifetimeMinutes = 10
            }));

            var service = new AuthService(
                dbContext,
                passwordHasher,
                new PasswordPolicyValidator(),
                tokenService,
                clock,
                new Reeve.Tests.Shared.OidcConfigFromStore(Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(dbContext, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance)),
                Options.Create(new JwtOptions
                {
                    Issuer = "Reeve.Tests",
                    Audience = "Reeve.Tests.Clients",
                    SigningKey = "test-signing-key-change-before-production-1234567890",
                    AccessTokenLifetimeMinutes = 15,
                    RefreshTokenLifetimeDays = 30,
                    BootstrapChangeTokenLifetimeMinutes = 10
                }),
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

            return new LoginFixture(dbContext, cache, service, userId, freshSheetSize);
        }

        public async ValueTask DisposeAsync()
        {
            cache.Dispose();
            await dbContext.DisposeAsync();
        }
    }
}
