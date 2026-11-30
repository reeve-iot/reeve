using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Application.Bootstrap;
using Reeve.Application.Devices;
using Reeve.Contracts;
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

    private AuthService Service()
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
                Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, DeploymentCapabilities.All);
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
}
