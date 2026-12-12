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

    private const string Issuer = "https://auth.example.com/application/o/reeve/";

    private async Task SeedLinkedAdministratorAsync()
    {
        var admin = new User(Guid.NewGuid(), "root", "Root", null, UserStatus.Active, true);
        db.Users.Add(admin);
        db.UserRoles.Add(new UserRole(admin.Id, Reeve.Infrastructure.Persistence.SeedData.SeedIds.AdministratorRoleId, Now));
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), admin.Id, Issuer, "root-subject", "Authentik", Now));
        await db.SaveChangesAsync();
    }

    private async Task AssertRefusedAndUnchangedAsync(UpdateOidcSettingsRequest request)
    {
        var before = await store.GetOidcAsync();

        var act = () => Service().UpdateOidcAsync(Guid.NewGuid(), request);

        await act.Should().ThrowAsync<IntegrationConfigurationException>();
        var after = await store.GetOidcAsync();
        after.Enabled.Should().Be(before.Enabled);
        after.DisableLocalLogin.Should().Be(before.DisableLocalLogin);
        after.Providers.Select(provider => provider.Name).Should().Equal(before.Providers.Select(provider => provider.Name));
    }

    [Fact]
    public async Task Local_login_cannot_be_disabled_while_OIDC_itself_is_off()
    {
        await SeedLinkedAdministratorAsync();

        await AssertRefusedAndUnchangedAsync(Request(false, true, Provider()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_login_cannot_be_disabled_without_a_provider_to_sign_in_through(bool localLoginAlreadyDisabled)
    {
        await SeedLinkedAdministratorAsync();
        await store.SaveOidcAsync(Request(true, localLoginAlreadyDisabled, Provider("Current")), Now);

        await AssertRefusedAndUnchangedAsync(Request(true, true));
    }

    [Fact]
    public async Task OIDC_cannot_be_enabled_without_a_provider()
    {
        await AssertRefusedAndUnchangedAsync(Request(true, false));
    }

    [Fact]
    public async Task OIDC_cannot_be_turned_off_while_local_login_is_disabled()
    {
        await SeedLinkedAdministratorAsync();
        await store.SaveOidcAsync(Request(true, true, Provider("Current")), Now);

        await AssertRefusedAndUnchangedAsync(Request(false, false, Provider("Current")));
    }

    [Fact]
    public async Task Local_login_is_disabled_when_OIDC_is_on_with_a_provider_and_an_administrator_has_a_linked_identity()
    {
        await SeedLinkedAdministratorAsync();
        db.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), IntegrationKind.Oidc, IntegrationHealthStatus.NotConfigured, null, null));
        await db.SaveChangesAsync();

        var response = await Service().UpdateOidcAsync(Guid.NewGuid(), Request(true, true, Provider()));

        response.DisableLocalLogin.Should().BeTrue();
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
