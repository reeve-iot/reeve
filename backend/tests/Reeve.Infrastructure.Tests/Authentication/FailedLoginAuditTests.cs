using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class FailedLoginAuditTests : IAsyncDisposable
{
    private const string Password = "Wrong!Pass-never-logged-1";

    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    private AuthService Service(bool logSensitiveData = true, int maxAttempts = 5)
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var jwt = new JwtOptions
        {
            Issuer = "Reeve.Tests",
            Audience = "Reeve.Tests.Clients",
            SigningKey = "test-signing-key-change-before-production-1234567890",
        };

        return new AuthService(
            _dbContext,
            new Pbkdf2PasswordHasher(),
            new PasswordPolicyValidator(),
            new JwtTokenService(Options.Create(jwt)),
            clock,
            new Reeve.Tests.Shared.OidcConfigFromStore(Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(_dbContext, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance)),
            Options.Create(new OidcOptions { StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234" }),
            new LoginAttemptGate(clock, Options.Create(new LoginLockoutOptions { MaxAttempts = maxAttempts }), NullLogger<LoginAttemptGate>.Instance),
            Substitute.For<IOidcBackchannelClient>(),
            TestDomainMetrics.Create(),
            totpService: null!,
            webAuthnService: null!,
            backupCodeService: null!,
            authorizationService: null!,
            new InMemoryOidcHandoffStore(clock),
            Options.Create(new BabyMonitorOptions()),
                Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, DeploymentCapabilities.All, SignInAudits.With(logSensitiveData), Substitute.For<Reeve.Application.Authentication.ISessionStore>());
    }

    [Fact]
    public async Task A_sign_in_for_an_unknown_name_records_that_name_and_nothing_of_the_password()
    {
        var act = () => Service().LoginAsync(new LoginRequest("ghost-admin", Password), IPAddress.Loopback);
        await act.Should().ThrowAsync<InvalidCredentialsException>();

        var row = _dbContext.AuditEntries.Should().ContainSingle(e => e.EventType == "auth.login.failed").Subject;
        row.UserId.Should().BeNull();
        row.MetadataJson.Should().Contain("ghost-admin").And.NotContain(Password);
        row.Description.Should().NotContain(Password);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sign_in_for_an_unknown_name_names_the_address_and_the_name_only_when_sign_in_data_is_logged(bool logged)
    {
        var act = () => Service(logged).LoginAsync(new LoginRequest("ghost-admin", Password), IPAddress.Loopback);
        await act.Should().ThrowAsync<InvalidCredentialsException>();

        var row = _dbContext.AuditEntries.Should().ContainSingle(e => e.EventType == "auth.login.failed").Subject;
        row.UserId.Should().BeNull();
        row.Description.Should().Be(logged ? "Failed login attempt (user not found). Source 127.0.0.1." : "Failed login attempt (user not found).");
        row.MetadataJson.Should().Be(logged ? """{"userName":"ghost-admin"}""" : null);
    }

    [Theory]
    [InlineData(UserStatus.Active, true, "Failed login attempt. Source 127.0.0.1.")]
    [InlineData(UserStatus.Active, false, "Failed login attempt.")]
    [InlineData(UserStatus.Disabled, true, "Login attempt on inactive account. Source 127.0.0.1.")]
    [InlineData(UserStatus.Disabled, false, "Login attempt on inactive account.")]
    public async Task A_refused_password_of_an_account_names_the_address_only_when_sign_in_data_is_logged(UserStatus status, bool logged, string description)
    {
        var user = new User(Guid.NewGuid(), "alice", "alice", "alice@example.com", status, false);
        _dbContext.Users.Add(user);
        await _dbContext.SaveChangesAsync();

        var act = () => Service(logged).LoginAsync(new LoginRequest("alice", Password), IPAddress.Loopback);
        await act.Should().ThrowAsync<InvalidCredentialsException>();

        var row = _dbContext.AuditEntries.Should().ContainSingle(e => e.EventType == "auth.login.failed").Subject;
        row.UserId.Should().Be(user.Id);
        row.Description.Should().Be(description);
        row.MetadataJson.Should().BeNull();
    }

    [Theory]
    [InlineData(true, "Sign-in refused: too many failed attempts from 127.0.0.1.")]
    [InlineData(false, "Sign-in refused: too many failed attempts.")]
    public async Task A_blocked_address_is_named_only_when_sign_in_data_is_logged(bool logged, string description)
    {
        var service = Service(logged, maxAttempts: 1);
        var act = () => service.LoginAsync(new LoginRequest("ghost-admin", Password), IPAddress.Loopback);
        await act.Should().ThrowAsync<InvalidCredentialsException>();

        await act.Should().ThrowAsync<LoginAddressBlockedException>();

        var row = _dbContext.AuditEntries.Should().ContainSingle(e => e.EventType == "auth.login.blocked").Subject;
        row.UserId.Should().BeNull();
        row.Description.Should().Be(description);
        row.MetadataJson.Should().BeNull();
    }
}
