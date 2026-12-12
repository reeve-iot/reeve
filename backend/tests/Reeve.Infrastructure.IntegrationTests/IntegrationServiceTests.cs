using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class IntegrationServiceTests
{
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly Guid actorUserId = Guid.NewGuid();

    public IntegrationServiceTests()
    {
        systemClock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task UpdateOidcAsync_throws_when_DisableLocalLogin_but_OIDC_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_throws_when_DisableLocalLogin_but_OIDC_is_disabled));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());

        var request = new UpdateOidcSettingsRequest(false, true, []);

        var action = () => service.UpdateOidcAsync(actorUserId, request);

        await action.Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("Standard login can only be disabled when OIDC is enabled.");
    }

    [Fact]
    public async Task UpdateOidcAsync_throws_when_DisableLocalLogin_but_no_providers_configured()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_throws_when_DisableLocalLogin_but_no_providers_configured));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());

        var request = new UpdateOidcSettingsRequest(true, true, []);

        var action = () => service.UpdateOidcAsync(actorUserId, request);

        await action.Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("At least one OIDC provider must be configured when standard login is disabled.");
    }

    [Fact]
    public async Task UpdateOidcAsync_throws_when_DisableLocalLogin_but_no_admin_is_linked()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_throws_when_DisableLocalLogin_but_no_admin_is_linked));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());

        var request = new UpdateOidcSettingsRequest(true, true, [CreateProviderRequest()]);

        var action = () => service.UpdateOidcAsync(actorUserId, request);

        await action.Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("Standard login can only be disabled when at least one administrator has a linked OIDC identity.");
    }

    [Fact]
    public async Task UpdateOidcAsync_throws_when_disabling_OIDC_while_local_login_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_throws_when_disabling_OIDC_while_local_login_is_disabled));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());

        await store.SaveOidcAsync(new UpdateOidcSettingsRequest(true, true, [CreateProviderRequest()]), DateTimeOffset.UtcNow);

        var request = new UpdateOidcSettingsRequest(false, false, [CreateProviderRequest()]);

        var action = () => service.UpdateOidcAsync(actorUserId, request);

        await action.Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("Cannot disable OIDC when standard login is disabled. Re-enable standard login first.");
    }

    [Fact]
    public async Task UpdateOidcAsync_throws_when_removing_all_providers_while_local_login_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_throws_when_removing_all_providers_while_local_login_is_disabled));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());

        await store.SaveOidcAsync(new UpdateOidcSettingsRequest(true, true, [CreateProviderRequest()]), DateTimeOffset.UtcNow);

        var request = new UpdateOidcSettingsRequest(true, true, []);

        var action = () => service.UpdateOidcAsync(actorUserId, request);

        await action.Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("Cannot remove all OIDC providers when standard login is disabled.");
    }

    [Fact]
    public async Task UpdateOidcAsync_succeeds_when_DisableLocalLogin_is_true_and_admin_is_linked()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_succeeds_when_DisableLocalLogin_is_true_and_admin_is_linked));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());

        var issuer = "https://auth.example.com/";
        var providerRequest = CreateProviderRequest() with { Issuer = issuer };

        var admin = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, true);
        dbContext.Users.Add(admin);
        dbContext.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), admin.Id, issuer, "sub-123", "Provider", DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var request = new UpdateOidcSettingsRequest(true, true, [providerRequest]);

        var response = await service.UpdateOidcAsync(actorUserId, request);

        response.DisableLocalLogin.Should().BeTrue();
        response.AdministratorHasLinkedIdentity.Should().BeTrue();
    }

    [Fact]
    public async Task UpdateOidcAsync_reports_no_linked_administrator_when_only_a_non_admin_is_linked()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_reports_no_linked_administrator_when_only_a_non_admin_is_linked));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());
        var issuer = "https://auth.example.com/";
        var member = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, true);
        dbContext.Users.Add(member);
        dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), member.Id, issuer, "sub-456", "Provider", DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var response = await service.UpdateOidcAsync(actorUserId,
            new UpdateOidcSettingsRequest(true, false, [CreateProviderRequest() with { Issuer = issuer }]));

        response.AdministratorHasLinkedIdentity.Should().BeFalse();
    }

    [Fact]
    public async Task GetIntegrationsAsync_lists_the_host_integrations_and_leaves_out_plugin_instance_statuses()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetIntegrationsAsync_lists_the_host_integrations_and_leaves_out_plugin_instance_statuses));
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var service = new IntegrationService(dbContext, store, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authorizationService, systemClock, pluginInstanceManager, poolHostRefusals: FixedPoolHostRefusals.Never());
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, DateTimeOffset.UtcNow));
        dbContext.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), instanceId, IntegrationHealthStatus.Unknown, null, null));
        await dbContext.SaveChangesAsync();

        var integrations = await service.GetIntegrationsAsync(actorUserId);
        var health = await service.GetHealthAsync(actorUserId);

        var kinds = await dbContext.IntegrationStatuses.Where(status => status.Kind != null).Select(status => status.Kind!.Value.ToString()).ToListAsync();
        kinds.Should().Contain(nameof(IntegrationKind.Oidc));
        integrations.Statuses.Select(status => status.Kind).Should().BeEquivalentTo(kinds);
        health.Statuses.Select(status => status.Kind).Should().BeEquivalentTo(kinds);
    }

    private static OidcProviderConfigurationRequest CreateProviderRequest() =>
        new(Guid.NewGuid(), "Test", "https://auth.example.com", null, "https://auth.example.com/auth", "https://auth.example.com/token", "client-id", "secret", "openid", "/callback", true, false, null);
}
