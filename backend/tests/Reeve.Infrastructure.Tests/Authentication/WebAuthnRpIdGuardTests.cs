using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Fido2NetLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Xunit;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnRpIdGuardTests
{
    private const string SafeRpId = "reeve.legit.example.com";
    private const string MaliciousHost = "attacker-sibling.evil.example";

    private static ReeveDbContext CreateInMemoryDbContext()
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(opts);
    }

    private static (ReeveDbContext dbContext, Guid userId) CreateDbContextWithUser()
    {
        var dbContext = CreateInMemoryDbContext();
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "rp_guard_user", "RP Guard User",
            "rpguard@example.com", UserStatus.Active, false));
        dbContext.SaveChanges();
        return (dbContext, userId);
    }

    private static WebAuthnService CreateService(ReeveDbContext dbContext, string rpId, string origin)
    {
        var options = new WebAuthnOptions
        {
            RpId = rpId,
            RpName = "Test RP",
            AllowedOrigins = [origin],
            SignCountStrictness = WebAuthnSignCountStrictness.Strict,
            ChallengeTtlSeconds = 300,
        };
        var optionsWrapper = Options.Create(options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var challengeStore = new InMemoryWebAuthnChallengeStore(cache, optionsWrapper);
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var passwordHasher = Substitute.For<IPasswordHasher>();
        var auditWriter = Substitute.For<IAuditWriter>();

        return new WebAuthnService(
            dbContext,
            challengeStore,
            totpChallengeStore,
            passwordHasher,
            clock,
            auditWriter,
            new BackupCodeService(dbContext, clock, DeploymentCapabilities.All),
            DeploymentCapabilities.All,
            optionsWrapper);
    }

    [Fact]
    public async Task EnrollmentOptions_carry_configured_rpid_not_malicious_host()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, rpId: SafeRpId, origin: $"https://{SafeRpId}");

        var result = await service.BeginEnrollmentAsync(userId, "Guard Test Key");

        var creationOptions = CredentialCreateOptions.FromJson(result.OptionsJson);
        creationOptions.Rp.Id.Should().Be(SafeRpId,
            "the enrolment options must use WebAuthnOptions.RpId");
        creationOptions.Rp.Id.Should().NotBe(MaliciousHost,
            "a malicious host must never become the RP ID");
    }

    [Fact]
    public void WebAuthnService_constructor_has_no_IHttpContextAccessor_parameter()
    {
        var constructors = typeof(WebAuthnService).GetConstructors();
        foreach (var ctor in constructors)
        {
            var hasAccessor = ctor.GetParameters().Any(p =>
                typeof(Microsoft.AspNetCore.Http.IHttpContextAccessor)
                    .IsAssignableFrom(p.ParameterType));

            hasAccessor.Should().BeFalse(
                "WebAuthnService must NOT accept IHttpContextAccessor — RP ID must come from static configuration, " +
                "not from request headers. Adding IHttpContextAccessor would allow attacker-controlled " +
                "Host headers to become the RP ID.");
        }
    }

    [Fact]
    public async Task RpId_in_options_matches_configured_value_exactly()
    {
        var customRpId = "custom.homeassistant.local";
        var (dbContext, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, rpId: customRpId, origin: $"https://{customRpId}");

        var result = await service.BeginEnrollmentAsync(userId, "Custom RpId Test");
        var opts = CredentialCreateOptions.FromJson(result.OptionsJson);

        opts.Rp.Id.Should().Be(customRpId, "configured RpId must flow through unmodified");
    }
}
