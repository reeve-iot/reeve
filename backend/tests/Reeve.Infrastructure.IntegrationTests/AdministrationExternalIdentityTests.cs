using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AdministrationExternalIdentityTests
{
    private const string Issuer = "https://auth.example.com/application/o/reeve/";

    [Fact]
    public async Task UnlinkExternalIdentityAsync_removes_the_link_and_audits_it()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UnlinkExternalIdentityAsync_removes_the_link_and_audits_it));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var link = new ExternalIdentityLink(Guid.NewGuid(), member.Id, Issuer, "subject-1", "Authentik", clock.UtcNow);
        dbContext.ExternalIdentityLinks.Add(link);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        var response = await service.UnlinkExternalIdentityAsync(admin.Id, member.Id, link.Id);

        response.ExternalIdentityLinks.Should().BeEmpty();
        dbContext.ExternalIdentityLinks.Should().BeEmpty();
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.admin-unlinked");
    }

    [Fact]
    public async Task UnlinkExternalIdentityAsync_revokes_the_targets_active_sessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UnlinkExternalIdentityAsync_revokes_the_targets_active_sessions));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var link = new ExternalIdentityLink(Guid.NewGuid(), member.Id, Issuer, "subject-1", "Authentik", clock.UtcNow);
        dbContext.ExternalIdentityLinks.Add(link);
        await dbContext.SaveChangesAsync();
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, sessionStore);

        await service.UnlinkExternalIdentityAsync(admin.Id, member.Id, link.Id);

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(member.Id);
    }

    [Fact]
    public async Task UnlinkExternalIdentityAsync_requires_the_users_manage_permission()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UnlinkExternalIdentityAsync_requires_the_users_manage_permission));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var actor = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var owner = await CreateUserAsync(dbContext, "owner", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var link = new ExternalIdentityLink(Guid.NewGuid(), owner.Id, Issuer, "subject-1", "Authentik", clock.UtcNow);
        dbContext.ExternalIdentityLinks.Add(link);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, authorizationService: new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock));

        var act = () => service.UnlinkExternalIdentityAsync(actor.Id, owner.Id, link.Id);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        dbContext.ExternalIdentityLinks.Should().ContainSingle();
    }

    [Fact]
    public async Task LinkExternalIdentityAsync_requires_the_users_manage_permission()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LinkExternalIdentityAsync_requires_the_users_manage_permission));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var actor = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var owner = await CreateUserAsync(dbContext, "owner", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var providerId = await ConfigureProviderAsync(dbContext);
        var service = CreateService(dbContext, authorizationService: new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock));

        var act = () => service.LinkExternalIdentityAsync(actor.Id, owner.Id, new LinkExternalIdentityRequest(providerId, "subject-1"));

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        dbContext.ExternalIdentityLinks.Should().BeEmpty();
    }

    [Fact]
    public async Task UnlinkExternalIdentityAsync_rejects_a_link_that_belongs_to_another_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UnlinkExternalIdentityAsync_rejects_a_link_that_belongs_to_another_user));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var owner = await CreateUserAsync(dbContext, "owner", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var bystander = await CreateUserAsync(dbContext, "bystander", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var link = new ExternalIdentityLink(Guid.NewGuid(), owner.Id, Issuer, "subject-1", "Authentik", clock.UtcNow);
        dbContext.ExternalIdentityLinks.Add(link);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        var act = () => service.UnlinkExternalIdentityAsync(admin.Id, bystander.Id, link.Id);

        await act.Should().ThrowAsync<ExternalIdentityLinkNotFoundException>();
        dbContext.ExternalIdentityLinks.Should().ContainSingle();
    }

    [Fact]
    public async Task LinkExternalIdentityAsync_attaches_the_configured_providers_issuer()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LinkExternalIdentityAsync_attaches_the_configured_providers_issuer));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var providerId = await ConfigureProviderAsync(dbContext);
        var service = CreateService(dbContext);

        var response = await service.LinkExternalIdentityAsync(admin.Id, member.Id, new LinkExternalIdentityRequest(providerId, "  subject-moved  "));

        var linked = response.ExternalIdentityLinks.Should().ContainSingle().Subject;
        linked.Issuer.Should().Be(Issuer);
        linked.ProviderName.Should().Be("Authentik");
        linked.Subject.Should().Be("subject-moved");
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.admin-linked");
    }

    [Fact]
    public async Task LinkExternalIdentityAsync_reports_which_account_already_owns_the_identity()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LinkExternalIdentityAsync_reports_which_account_already_owns_the_identity));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var target = await CreateUserAsync(dbContext, "target", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var providerId = await ConfigureProviderAsync(dbContext);
        dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), member.Id, Issuer, "subject-taken", "Authentik", clock.UtcNow));
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        var act = () => service.LinkExternalIdentityAsync(admin.Id, target.Id, new LinkExternalIdentityRequest(providerId, "subject-taken"));

        (await act.Should().ThrowAsync<DuplicateResourceException>())
            .Which.Message.Should().Contain("member");
    }

    [Fact]
    public async Task LinkExternalIdentityAsync_rejects_an_unconfigured_provider()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LinkExternalIdentityAsync_rejects_an_unconfigured_provider));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        await ConfigureProviderAsync(dbContext);
        var service = CreateService(dbContext);

        var act = () => service.LinkExternalIdentityAsync(admin.Id, member.Id, new LinkExternalIdentityRequest(Guid.NewGuid(), "subject-1"));

        await act.Should().ThrowAsync<OidcProviderNotFoundException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Linking_and_unlinking_an_identity_record_its_subject_only_when_sign_in_data_is_logged(bool logged)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(Linking_and_unlinking_an_identity_record_its_subject_only_when_sign_in_data_is_logged)}_{logged}");
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        dbContext.LocalCredentials.Add(new LocalCredential(member.Id, "hash", false, false, clock.UtcNow, null));
        await dbContext.SaveChangesAsync();
        var providerId = await ConfigureProviderAsync(dbContext);
        var service = CreateService(dbContext, logSensitiveData: logged);

        var linked = await service.LinkExternalIdentityAsync(admin.Id, member.Id, new LinkExternalIdentityRequest(providerId, "subject-recorded"));
        await service.UnlinkExternalIdentityAsync(admin.Id, member.Id, linked.ExternalIdentityLinks.Single().Id);

        foreach (var (eventType, property) in new[] { ("auth.oidc.admin-linked", "subject"), ("auth.oidc.admin-unlinked", "Subject") })
        {
            var entry = dbContext.AuditEntries.Should().ContainSingle(candidate => candidate.EventType == eventType).Subject;
            entry.UserId.Should().Be(admin.Id);
            entry.Description.Should().Contain("'member'").And.NotContain("subject-recorded");
            using var metadata = JsonDocument.Parse(entry.MetadataJson!);
            metadata.RootElement.GetProperty("UserName").GetString().Should().Be("member");
            metadata.RootElement.GetProperty("provider").GetString().Should().Be("Authentik");
            metadata.RootElement.GetProperty("Issuer").GetString().Should().Be(Issuer);
            metadata.RootElement.TryGetProperty(property, out _).Should().Be(logged);
            entry.MetadataJson!.Contains("subject-recorded", StringComparison.Ordinal).Should().Be(logged);
        }
    }

    private static async Task<Guid> ConfigureProviderAsync(ReeveDbContext dbContext)
    {
        var providerId = Guid.NewGuid();
        await CreateSettingsStore(dbContext)
            .SaveOidcAsync(
                new UpdateOidcSettingsRequest(true, false,
                [
                    new OidcProviderConfigurationRequest(
                        providerId,
                        "Authentik",
                        Issuer,
                        $"{Issuer}.well-known/openid-configuration",
                        "https://auth.example.com/application/o/authorize/",
                        "https://auth.example.com/application/o/token/",
                        "reeve-client",
                        "super-secret",
                        "openid profile email",
                        "/oidc/callback",
                        AutoProvisionUsers: true,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                ]),
                DateTimeOffset.UtcNow);
        return providerId;
    }

    private static IntegrationSettingsStore CreateSettingsStore(ReeveDbContext dbContext)
    {
        return Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
    }

    private static AdministrationService CreateService(
        ReeveDbContext dbContext,
        ISessionStore? sessionStore = null,
        IAuthorizationService? authorizationService = null,
        bool logSensitiveData = true)
    {
        if (authorizationService is null)
        {
            var substitute = Substitute.For<IAuthorizationService>();
            substitute.GetGrantablePermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlySet<string>?)null);
            authorizationService = substitute;
        }

        var settingsStore = CreateSettingsStore(dbContext);

        return new AdministrationService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), dbContext.WorkflowStore(),
            WorkflowContextForTests.TransactionFor(dbContext),
            new Pbkdf2PasswordHasher(),
            new PasswordPolicyValidator(),
            authorizationService,
            sessionStore ?? Substitute.For<ISessionStore>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(),
            new TestClock(DateTimeOffset.UtcNow),
            new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore),
            new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore)), HomeConfigs.Over(dbContext), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>(), SignInAudits.With(logSensitiveData));
    }

    private static async Task<User> CreateUserAsync(ReeveDbContext dbContext, string userName, Guid roleId, DateTimeOffset now)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, roleId == SeedIds.AdministratorRoleId);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, now));
        await dbContext.SaveChangesAsync();
        return user;
    }
}
