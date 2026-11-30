using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class OidcIntegrationStatusTests
{
    private static readonly OidcProviderConfig Provider = new(
        Guid.NewGuid(), "idp", "https://idp.example.invalid/", "https://idp.example.invalid/.well-known/openid-configuration",
        "https://idp.example.invalid/authorize", "https://idp.example.invalid/token", "reeve", "secret",
        "openid", "/oidc/callback", false, false, null, false, false);

    private static IntegrationSummaryResponse Stored(IntegrationHealthStatus status, DateTimeOffset? checkedAt = null) =>
        new(nameof(IntegrationKind.Oidc), status.ToString(), checkedAt, null);

    [Fact]
    public void A_saved_provider_that_was_never_contacted_is_reported_as_configured_not_checked()
    {
        var reported = OidcIntegrationStatus.Reported(Stored(OidcIntegrationStatus.For(configured: true)), managed: null);

        reported.HealthStatus.Should().NotBe(nameof(IntegrationHealthStatus.Healthy));
        reported.HealthStatus.Should().Be(nameof(IntegrationHealthStatus.ConfiguredNotChecked));
        reported.LastSuccessfulCheckAtUtc.Should().BeNull();
    }

    [Fact]
    public void A_stored_healthy_status_is_never_reported_because_nothing_checks_the_provider()
    {
        var reported = OidcIntegrationStatus.Reported(Stored(IntegrationHealthStatus.Healthy, DateTimeOffset.UtcNow), managed: null);

        reported.HealthStatus.Should().Be(nameof(IntegrationHealthStatus.ConfiguredNotChecked));
        reported.LastSuccessfulCheckAtUtc.Should().BeNull();
    }

    [Fact]
    public void A_disabled_integration_stays_not_configured()
    {
        var reported = OidcIntegrationStatus.Reported(Stored(OidcIntegrationStatus.For(configured: false)), managed: null);

        reported.HealthStatus.Should().Be(nameof(IntegrationHealthStatus.NotConfigured));
    }

    [Theory]
    [InlineData(true, 1, IntegrationHealthStatus.ConfiguredNotChecked)]
    [InlineData(false, 1, IntegrationHealthStatus.NotConfigured)]
    [InlineData(true, 0, IntegrationHealthStatus.NotConfigured)]
    public void A_managed_section_is_reported_from_what_it_declares(bool enabled, int providers, IntegrationHealthStatus expected)
    {
        var managed = new OidcConfig(enabled, false, Enumerable.Repeat(Provider, providers).ToList());

        var reported = OidcIntegrationStatus.Reported(Stored(IntegrationHealthStatus.Healthy, DateTimeOffset.UtcNow), managed);

        reported.HealthStatus.Should().Be(expected.ToString());
        reported.LastSuccessfulCheckAtUtc.Should().BeNull();
    }
}
