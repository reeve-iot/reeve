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
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class AccountSelfServiceTests : IAsyncDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.AccountSelfService);

    private readonly Guid _userId = Guid.NewGuid();
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    private static ISystemClock Clock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        return clock;
    }

    private BackupCodeService BackupCodes(IDeploymentCapabilities capabilities) =>
        new(_dbContext, Clock(), capabilities, argon2MemoryKiB: 8, argon2Iterations: 1);

    private WebAuthnService WebAuthn(IDeploymentCapabilities capabilities)
    {
        var options = Options.Create(new WebAuthnOptions
        {
            RpId = "test.example.com",
            RpName = "Reeve Test",
            AllowedOrigins = ["https://test.example.com"],
            ChallengeTtlSeconds = 300,
        });
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new WebAuthnService(
            _dbContext,
            new InMemoryWebAuthnChallengeStore(cache, options),
            new InMemoryTotpChallengeStore(cache),
            CheapHashing.Passwords(),
            Clock(),
            Substitute.For<IAuditWriter>(),
            BackupCodes(capabilities),
            capabilities,
            options);
    }

    private TotpService Totp(IDeploymentCapabilities capabilities) =>
        new(
            _dbContext,
            new TotpSecretEncryptor(new EphemeralDataProtectionProvider()),
            new InMemoryTotpChallengeStore(new MemoryCache(new MemoryCacheOptions())),
            CheapHashing.Passwords(),
            Clock(),
            Substitute.For<IAuditWriter>(),
            BackupCodes(capabilities),
            WebAuthn(capabilities),
            capabilities,
            LoginAttemptGates.InMemory(Clock()),
            NullLogger<TotpService>.Instance);

    private AuthService Auth(IDeploymentCapabilities capabilities)
    {
        var clock = Clock();
        var jwt = new JwtOptions
        {
            Issuer = "Reeve.Tests",
            Audience = "Reeve.Tests.Clients",
            SigningKey = "test-signing-key-change-before-production-1234567890",
        };
        return new AuthService(
            _dbContext,
            CheapHashing.Passwords(),
            new PasswordPolicyValidator(),
            new JwtTokenService(Options.Create(jwt)),
            clock,
            new Reeve.Tests.Shared.OidcConfigFromStore(Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(_dbContext, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance)),
            Options.Create(jwt),
            Options.Create(new OidcOptions { StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234" }),
            new LoginAttemptGate(new InMemoryRateLimitStorage(clock), Options.Create(new RateLimitingStorageOptions()), Options.Create(new LoginLockoutOptions()), NullLogger<LoginAttemptGate>.Instance),
            Options.Create(new ClientFeaturesOptions()),
            Substitute.For<IOidcBackchannelClient>(),
            TestDomainMetrics.Create(),
            totpService: null!,
            webAuthnService: null!,
            backupCodeService: null!,
            new SafeModeState(false, null),
            authorizationService: null!,
            new InMemoryOidcHandoffStore(clock),
            Options.Create(new BabyMonitorOptions()),
            ManagedFeatureSet.None,
            capabilities);
    }

    private static async Task RefusedAsync(Func<Task> act) =>
        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("account-self-service");

    [Fact]
    public async Task Changing_the_password_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => Auth(Off).ChangePasswordAsync(_userId, "Old!Passw0rd-1", "New!Passw0rd-2"));
    }

    [Fact]
    public async Task Changing_the_password_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => Auth(DeploymentCapabilities.All).ChangePasswordAsync(_userId, "Old!Passw0rd-1", "New!Passw0rd-2");
        await act.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task Creating_a_password_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => Auth(Off).CreatePasswordAsync(_userId, "New!Passw0rd-2"));
    }

    [Fact]
    public async Task Creating_a_password_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => Auth(DeploymentCapabilities.All).CreatePasswordAsync(_userId, "New!Passw0rd-2");
        await act.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task Starting_totp_enrolment_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => Totp(Off).BeginEnrollmentAsync(_userId));
    }

    [Fact]
    public async Task Starting_totp_enrolment_succeeds_while_the_switch_is_on()
    {
        _dbContext.Users.Add(new User(_userId, "desk_user", "Desk User", "desk@test.local", UserStatus.Active, false));
        await _dbContext.SaveChangesAsync();

        var result = await Totp(DeploymentCapabilities.All).BeginEnrollmentAsync(_userId);

        result.Secret.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Confirming_totp_enrolment_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => Totp(Off).ConfirmEnrollmentAsync(_userId, "123456"));
    }

    [Fact]
    public async Task Confirming_totp_enrolment_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => Totp(DeploymentCapabilities.All).ConfirmEnrollmentAsync(_userId, "123456");
        await act.Should().ThrowAsync<TotpNotEnrolledException>();
    }

    [Fact]
    public async Task Removing_totp_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => Totp(Off).DisableAsync(_userId, "Old!Passw0rd-1"));
    }

    [Fact]
    public async Task Removing_totp_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => Totp(DeploymentCapabilities.All).DisableAsync(_userId, "Old!Passw0rd-1");
        await act.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task Regenerating_backup_codes_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => BackupCodes(Off).RegenerateAsync(_userId));
    }

    [Fact]
    public async Task Regenerating_backup_codes_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => BackupCodes(DeploymentCapabilities.All).RegenerateAsync(_userId);
        await act.Should().ThrowAsync<NoConfirmedSecondFactorException>();
    }

    [Fact]
    public async Task Starting_passkey_enrolment_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => WebAuthn(Off).BeginEnrollmentAsync(_userId, "Desk key"));
    }

    [Fact]
    public async Task Starting_passkey_enrolment_succeeds_while_the_switch_is_on()
    {
        _dbContext.Users.Add(new User(_userId, "desk_user", "Desk User", "desk@test.local", UserStatus.Active, false));
        await _dbContext.SaveChangesAsync();

        var result = await WebAuthn(DeploymentCapabilities.All).BeginEnrollmentAsync(_userId, "Desk key");
        result.EnrollmentChallengeToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Finishing_passkey_enrolment_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => WebAuthn(Off).FinishEnrollmentAsync(_userId, "token", "{}"));
    }

    [Fact]
    public async Task Finishing_passkey_enrolment_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => WebAuthn(DeploymentCapabilities.All).FinishEnrollmentAsync(_userId, "token", "{}");
        await act.Should().ThrowAsync<WebAuthnVerificationException>();
    }

    [Fact]
    public async Task Renaming_a_passkey_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => WebAuthn(Off).RenameCredentialAsync(_userId, Guid.NewGuid(), "Renamed"));
    }

    [Fact]
    public async Task Renaming_a_passkey_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => WebAuthn(DeploymentCapabilities.All).RenameCredentialAsync(_userId, Guid.NewGuid(), "Renamed");
        await act.Should().ThrowAsync<WebAuthnCredentialNotFoundException>();
    }

    [Fact]
    public async Task Removing_a_passkey_is_refused_while_the_switch_is_off()
    {
        await RefusedAsync(() => WebAuthn(Off).RevokeCredentialAsync(_userId, Guid.NewGuid(), "Old!Passw0rd-1"));
    }

    [Fact]
    public async Task Removing_a_passkey_goes_on_to_its_own_checks_while_the_switch_is_on()
    {
        var act = () => WebAuthn(DeploymentCapabilities.All).RevokeCredentialAsync(_userId, Guid.NewGuid(), "Old!Passw0rd-1");
        await act.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task A_system_caller_is_not_refused_while_the_switch_is_off()
    {
        var act = () => WebAuthn(Off).RenameCredentialAsync(_userId, Guid.NewGuid(), "Renamed", caller: CapabilityCaller.System);
        await act.Should().ThrowAsync<WebAuthnCredentialNotFoundException>();
    }
}
