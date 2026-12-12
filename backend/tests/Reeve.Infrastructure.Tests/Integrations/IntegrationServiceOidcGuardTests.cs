using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Integrations;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class IntegrationServiceOidcGuardTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IntegrationSettingsStore store;
    private readonly IFeatureConfig<OidcConfig> oidcConfig = Substitute.For<IFeatureConfig<OidcConfig>>();

    public IntegrationServiceOidcGuardTests()
    {
        store = IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();

    private static OidcProviderConfigurationRequest Provider(string name = "Authentik") => new(
        null, name, "https://auth.example.com/application/o/reeve/", "https://auth.example.com/.well-known/openid-configuration",
        "https://auth.example.com/authorize/", "https://auth.example.com/token/", "client", "secret", "openid profile email",
        "/api/auth/oidc/callback", false, false, null);

    private static UpdateOidcSettingsRequest Request(bool enabled, bool disableLocal, params OidcProviderConfigurationRequest[] providers) =>
        new(enabled, disableLocal, providers);

    private IntegrationService Service()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new IntegrationService(db, store, oidcConfig, Substitute.For<IAuthorizationService>(), clock, Substitute.For<IPluginInstanceManager>());
    }

    [Theory]
    [InlineData(false, true, 0, false)]
    [InlineData(false, true, 1, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(true, true, 0, true)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(false, false, 1, true)]
    [InlineData(false, false, 0, true)]
    public async Task A_configuration_that_could_lock_every_administrator_out_is_refused_and_nothing_is_saved(
        bool enabled, bool disableLocal, int providerCount, bool localLoginAlreadyDisabled)
    {
        await store.SaveOidcAsync(Request(true, localLoginAlreadyDisabled, Provider("Current")), Now);
        var before = await store.GetOidcAsync();
        var providers = Enumerable.Range(0, providerCount).Select(index => Provider($"Candidate {index}")).ToArray();

        var act = () => Service().UpdateOidcAsync(Guid.NewGuid(), Request(enabled, disableLocal, providers));

        await act.Should().ThrowAsync<IntegrationConfigurationException>();
        var after = await store.GetOidcAsync();
        after.Enabled.Should().Be(before.Enabled);
        after.DisableLocalLogin.Should().Be(before.DisableLocalLogin);
        after.Providers.Select(provider => provider.Name).Should().Equal(before.Providers.Select(provider => provider.Name));
    }

    [Fact]
    public async Task Enabling_OIDC_with_a_provider_while_keeping_local_login_is_saved()
    {
        db.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), IntegrationKind.Oidc, IntegrationHealthStatus.NotConfigured, null, null));
        await db.SaveChangesAsync();

        var response = await Service().UpdateOidcAsync(Guid.NewGuid(), Request(true, false, Provider()));

        response.Enabled.Should().BeTrue();
        response.DisableLocalLogin.Should().BeFalse();
        response.Providers.Should().ContainSingle().Which.Name.Should().Be("Authentik");
    }
}
