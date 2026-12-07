using Reeve.Infrastructure.Configuration.Managed;
using System.Reflection;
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

public sealed class WebAuthnEffectiveOriginsTests
{
    private const string RpId = "reeve.example.com";

    private static readonly string OfficialAndroidOrigin = ReeveAndroidApp.ReleaseOrigin;

    private const string OperatorAndroidOrigin =
        "android:apk-key-hash:SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";

    [Fact]
    public void An_operator_who_configured_only_RpId_gets_a_deployment_that_works_in_BOTH_a_browser_and_the_app()
    {
        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins([], RpId, trustOfficialAndroidApp: true);

        effective.Should().Contain(
            OfficialAndroidOrigin,
            "the released APK's origin is a constant the server knows and the operator cannot guess");
        effective.Should().Contain(
            "https://" + RpId,
            "otherwise RpId-only is a HALF-configured deployment that reports itself configured: "
            + "passkeys work on the phone and fail in the browser, and nothing anywhere says so");
    }

    [Fact]
    public void A_configured_web_origin_is_never_widened_with_a_derived_one()
    {
        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            ["https://app.example.com"], RpId, trustOfficialAndroidApp: true);

        effective.Should().Contain("https://app.example.com");
        effective.Should().NotContain(
            "https://" + RpId,
            "an operator who listed a web origin and deliberately omitted the apex keeps the list they wrote");
        effective.Should().Contain(OfficialAndroidOrigin);
    }

    [Fact]
    public void Blank_slots_are_dropped_and_do_not_count_as_a_configured_web_origin()
    {
        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            ["", "   "], RpId, trustOfficialAndroidApp: true);

        effective.Should().NotContain("");
        effective.Should().Contain("https://" + RpId);
    }

    [Fact]
    public void An_operator_android_origin_does_not_suppress_the_derived_web_origin()
    {
        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            [OperatorAndroidOrigin], RpId, trustOfficialAndroidApp: true);

        effective.Should().Contain(OperatorAndroidOrigin);
        effective.Should().Contain(OfficialAndroidOrigin);
        effective.Should().Contain("https://" + RpId);
    }

    [Fact]
    public void A_bare_certificate_fingerprint_silently_suppresses_the_derived_web_origin()
    {
        const string bareFingerprint =
            "4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9";

        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            [bareFingerprint], RpId, trustOfficialAndroidApp: true);

        effective.Should().NotContain(
            "https://" + RpId,
            "a bare fingerprint counts as a configured WEB origin, which is precisely why the browser "
            + "half of such a host dies on wrong_origin with nothing anywhere saying why");

        var corrected = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            [WebAuthnOriginPolicy.AndroidOriginFromCertificateFingerprint(bareFingerprint)],
            RpId,
            trustOfficialAndroidApp: true);

        corrected.Should().Contain(
            "https://" + RpId,
            "the encoding is the ONLY difference between a working deployment and a dead browser");
    }

    [Fact]
    public void The_official_android_origin_can_be_declined()
    {
        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            ["https://app.example.com"], RpId, trustOfficialAndroidApp: false);

        effective.Should().NotContain(OfficialAndroidOrigin);
        effective.Should().Equal("https://app.example.com");
    }

    [Fact]
    public void An_unconfigured_host_derives_nothing()
    {
        WebAuthnOriginPolicy.BuildEffectiveOrigins([], string.Empty, trustOfficialAndroidApp: true)
            .Should().BeEmpty();
    }

    [Fact]
    public void A_duplicate_of_the_official_origin_is_not_listed_twice()
    {
        var effective = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            ["https://app.example.com", OfficialAndroidOrigin], RpId, trustOfficialAndroidApp: true);

        effective.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task RpId_alone_is_enough_for_the_service_to_consider_itself_configured()
    {
        var (service, userId) = CreateService(new WebAuthnOptions { RpId = RpId, RpName = "Reeve" });

        var act = async () => await service.BeginEnrollmentAsync(userId, "Phone", cancellationToken: CancellationToken.None);

        await act.Should().NotThrowAsync<WebAuthnNotConfiguredException>();
    }

    [Fact]
    public async Task An_empty_RpId_still_answers_not_configured()
    {
        var (service, userId) = CreateService(new WebAuthnOptions { RpId = string.Empty, RpName = "Reeve" });

        var act = async () => await service.BeginEnrollmentAsync(userId, "Phone", cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<WebAuthnNotConfiguredException>(
            "WebAuthn stays OPTIONAL — an operator who never asked for it must keep the 503, not "
            + "acquire a half-working feature on upgrade");
    }

    [Fact]
    public void The_host_verifies_against_the_EFFECTIVE_set_not_the_configured_one()
    {
        var (service, _) = CreateService(new WebAuthnOptions { RpId = RpId, RpName = "Reeve" });

        var origins = ConfiguredFido2OriginsOf(service);

        origins.Should().Contain(
            OfficialAndroidOrigin,
            "the released app's origin must reach the Fido2 origin set, not merely be computed");
        origins.Should().Contain(
            "https://" + RpId,
            "and so must the derived web origin, or the browser half of an RpId-only host is dead");
    }

    [Fact]
    public void Declining_the_official_app_removes_it_from_what_the_host_verifies()
    {
        var (service, _) = CreateService(new WebAuthnOptions
        {
            RpId = RpId,
            RpName = "Reeve",
            AllowedOrigins = ["https://app.example.com"],
            TrustOfficialAndroidApp = false,
        });

        ConfiguredFido2OriginsOf(service).Should().NotContain(OfficialAndroidOrigin);
    }

    private static IReadOnlyCollection<string> ConfiguredFido2OriginsOf(WebAuthnService service)
    {
        var fido2Field = typeof(WebAuthnService)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .SingleOrDefault(field => field.FieldType == typeof(Fido2))
            ?? throw new InvalidOperationException(
                "WebAuthnService no longer holds a single Fido2 field — this guard must be re-pointed, not deleted.");

        var fido2 = fido2Field.GetValue(service)
            ?? throw new InvalidOperationException(
                "WebAuthnService built no Fido2 instance: the host considers itself unconfigured.");

        var configField = fido2.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .SingleOrDefault(field => field.FieldType == typeof(Fido2Configuration))
            ?? throw new InvalidOperationException(
                "Fido2 no longer holds a single Fido2Configuration field — this guard must be re-pointed, not deleted.");

        var configuration = (Fido2Configuration)(configField.GetValue(fido2)
            ?? throw new InvalidOperationException("Fido2 carries a null Fido2Configuration."));

        return configuration.Origins.ToArray();
    }

    private static (WebAuthnService Service, Guid UserId) CreateService(WebAuthnOptions options)
    {
        var dbContextOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        var dbContext = new ReeveDbContext(dbContextOptions);

        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "origin_user", "Origin User", "origin@test.local", UserStatus.Active, false));
        dbContext.SaveChanges();

        var optionsWrapper = Options.Create(options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);

        var service = new WebAuthnService(
            dbContext,
            new InMemoryWebAuthnChallengeStore(cache, optionsWrapper),
            new InMemoryTotpChallengeStore(cache),
            Substitute.For<IPasswordHasher>(),
            clock,
            Substitute.For<IAuditWriter>(),
            new BackupCodeService(dbContext, clock, DeploymentCapabilities.All),
            DeploymentCapabilities.All,
            optionsWrapper);

        return (service, userId);
    }
}
