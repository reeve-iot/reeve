using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Reeve.Application;
using Reeve.Application.Administration;
using Reeve.Application.Household;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AdministrationIntegrationHouseholdServiceTests
{
    [Fact]
    public async Task UpdateDeviceAssignmentAsync_updates_room_for_authorized_administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceAssignmentAsync_updates_room_for_authorized_administrator));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var room = new Room(Guid.NewGuid(), SeedIds.HomeId, "Kitchen", 10, "kitchen", clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "zigbee-1",
            "Kitchen Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.Rooms.Add(room);
        await dbContext.SaveChangesAsync();
        var authorizationService = Substitute.For<IAuthorizationService>().SeeingEveryDevice();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authorizationService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));

        var response = await service.UpdateDeviceAssignmentAsync(admin.Id, device.Id, new UpdateDeviceAssignmentRequest(room.Id));

        response.RoomId.Should().Be(room.Id);
        dbContext.LogicalDevices.Single(entity => entity.Id == device.Id).RoomId.Should().Be(room.Id);
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "devices.assignment.updated");
    }

    [Fact]
    public async Task UpdateDeviceAssignmentAsync_throws_for_household_member_without_manage_permission()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateDeviceAssignmentAsync_throws_for_household_member_without_manage_permission));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "zigbee-1",
            "Kitchen Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();
        var authorizationService = Substitute.For<IAuthorizationService>();
        authorizationService.EnsurePermissionAsync(member.Id, PermissionCodes.DevicesManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));

        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authorizationService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));
        var action = () => service.UpdateDeviceAssignmentAsync(member.Id, device.Id, new UpdateDeviceAssignmentRequest(Guid.NewGuid()));

        await action.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task CreateRoleAsync_persists_custom_role_with_permissions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRoleAsync_persists_custom_role_with_permissions));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var authService = Substitute.For<IAuthorizationService>();
        authService.GetGrantablePermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlySet<string>?)null);
        var service = CreateAdministrationService(dbContext, authService, clock);
        const string roleName = "Guest Custom";

        var response = await service.CreateRoleAsync(admin.Id, new CreateAdminRoleRequest(roleName, "Guest access", ["devices.view", "rooms.view"]));

        response.Name.Should().Be(roleName);
        response.PermissionCodes.Should().BeEquivalentTo(["devices.view", "rooms.view"]);
        dbContext.Roles.Should().Contain(role => role.Id == response.Id && role.Name == roleName);
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "admin.roles.created");
    }

    [Fact]
    public async Task UpdateUserDeviceAccessAsync_sets_hidden_override_and_applies_hidden_resolution()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserDeviceAccessAsync_sets_hidden_override_and_applies_hidden_resolution));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "zigbee-1",
            "Kitchen Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();
        var authService = Substitute.For<IAuthorizationService>();
        var service = CreateAdministrationService(dbContext, authService, clock);

        var response = await service.UpdateUserDeviceAccessAsync(admin.Id, member.Id, device.Id, new UpdateUserDeviceAccessRequest("Hidden"));

        response.OverrideMode.Should().Be("Hidden");
        response.CanView.Should().BeFalse();
        response.CanControl.Should().BeFalse();
        response.ResolutionSource.Should().Be("HiddenOverride");
        dbContext.DeviceAccessOverrides.Should().ContainSingle(entity => entity.UserId == member.Id && entity.LogicalDeviceId == device.Id && entity.Mode == DeviceAccessOverrideMode.Hidden);
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "admin.device_access.updated");
    }

    [Fact]
    public async Task UpdateOidcAsync_persists_provider_and_marks_integration_healthy()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateOidcAsync_persists_provider_and_marks_integration_healthy));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var authService = Substitute.For<IAuthorizationService>();
        var pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
        var service = new IntegrationService(dbContext, Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance), NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(), authService, clock, pluginInstanceManager);

        var response = await service.UpdateOidcAsync(
            admin.Id,
            new UpdateOidcSettingsRequest(
                true,
                false,
                [
                    new OidcProviderConfigurationRequest(
                        Guid.NewGuid(),
                        "Authentik",
                        "https://auth.example.com/application/o/reeve/",
                        "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                        "https://auth.example.com/application/o/authorize/",
                        "https://auth.example.com/application/o/token/",
                        "reeve-client",
                        "super-secret",
                        "openid profile email",
                        "/api/auth/oidc/callback",
                        true,
                        false,
                        null)
                ]));

        response.Enabled.Should().BeTrue();
        response.Providers.Should().ContainSingle(provider => provider.Name == "Authentik" && provider.HasClientSecret);
        dbContext.IntegrationStatuses.Single(entity => entity.Kind == IntegrationKind.Oidc).HealthStatus.Should().Be(IntegrationHealthStatus.ConfiguredNotChecked, "nothing has contacted the provider");
        dbContext.IntegrationStatuses.Single(entity => entity.Kind == IntegrationKind.Oidc).LastSuccessfulCheckAtUtc.Should().BeNull();
        dbContext.IntegrationSettings.Should().ContainSingle(setting => setting.IntegrationKey == "oidc");
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "integrations.oidc.updated");
    }

    [Fact]
    public async Task GetRoomsAsync_returns_ordered_room_counts_for_authorized_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetRoomsAsync_returns_ordered_room_counts_for_authorized_user));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var kitchen = new Room(Guid.NewGuid(), SeedIds.HomeId, "Kitchen", 2, "kitchen", clock.UtcNow);
        var attic = new Room(Guid.NewGuid(), SeedIds.HomeId, "Attic", 1, null, clock.UtcNow);
        dbContext.Rooms.AddRange(kitchen, attic);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "zigbee-room-1",
            "Kitchen Light",
            "Light",
            kitchen.Id,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "zigbee-room-2",
            "Kitchen Plug",
            "Switch",
            kitchen.Id,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();
        var authService = Substitute.For<IAuthorizationService>();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));

        var response = await service.GetRoomsAsync(admin.Id);

        response.Select(room => room.Name).Should().ContainInOrder("Attic", "Kitchen");
        response.Single(room => room.Id == kitchen.Id).DeviceCount.Should().Be(2);
        response.Single(room => room.Id == attic.Id).DeviceCount.Should().Be(0);
    }

    [Fact]
    public async Task CreateRoomAsync_persists_room_and_audit_entry()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRoomAsync_persists_room_and_audit_entry));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var authService = Substitute.For<IAuthorizationService>();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));

        var response = await service.CreateRoomAsync(admin.Id, new CreateRoomRequest("Office", 5, "desk"));

        response.Name.Should().Be("Office");
        response.SortOrder.Should().Be(5);
        response.Icon.Should().Be("desk");
        dbContext.Rooms.Should().Contain(room => room.Id == response.Id && room.Name == "Office" && room.SortOrder == 5 && room.Icon == "desk");
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "rooms.created");
    }

    [Fact]
    public async Task UpdateRoomAsync_updates_metadata_and_returns_device_count()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRoomAsync_updates_metadata_and_returns_device_count));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var room = new Room(Guid.NewGuid(), SeedIds.HomeId, "Kitchen", 1, "old", clock.UtcNow);
        dbContext.Rooms.Add(room);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "zigbee-room-update",
            "Kitchen Sensor",
            "Sensor",
            room.Id,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();
        var authService = Substitute.For<IAuthorizationService>();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));

        var response = await service.UpdateRoomAsync(admin.Id, room.Id, new UpdateRoomRequest("Living Room", 3, "sofa"));

        response.Name.Should().Be("Living Room");
        response.SortOrder.Should().Be(3);
        response.Icon.Should().Be("sofa");
        response.DeviceCount.Should().Be(1);
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "rooms.updated");
    }

    [Fact]
    public async Task UpdateRoleAsync_succeeds_for_household_member_role()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRoleAsync_succeeds_for_household_member_role));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var authService = Substitute.For<IAuthorizationService>();
        authService.GetGrantablePermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlySet<string>?)null);
        var service = CreateAdministrationService(dbContext, authService, clock);

        var response = await service.UpdateRoleAsync(admin.Id, SeedIds.HouseholdMemberRoleId,
            new UpdateAdminRoleRequest("Household Member", "Updated description.", []));

        response.Name.Should().Be("Household Member");
        response.IsSystem.Should().BeFalse();
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "admin.roles.updated");
    }

    [Fact]
    public async Task CreateRoomAsync_throws_for_duplicate_room_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRoomAsync_throws_for_duplicate_room_name));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        dbContext.Rooms.Add(new Room(Guid.NewGuid(), SeedIds.HomeId, "Office", 1, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        var authService = Substitute.For<IAuthorizationService>();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));
        var action = () => service.CreateRoomAsync(admin.Id, new CreateRoomRequest("Office", 2, null));

        await action.Should().ThrowAsync<DuplicateResourceException>();
    }

    private static AdministrationService CreateAdministrationService(ReeveDbContext dbContext, IAuthorizationService authService, ISystemClock clock)
    {
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);

        return new AdministrationService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), dbContext.WorkflowStore(),
            WorkflowContextForTests.TransactionFor(dbContext),
            new Pbkdf2PasswordHasher(),
            new PasswordPolicyValidator(),
            authService,
            Substitute.For<Reeve.Application.Authentication.ISessionStore>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(),
            clock,
            new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore),
            new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore)), HomeConfigs.Over(dbContext), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>(), SignInAudits.Recorded);
    }

    private static async Task<User> CreateUserAsync(ReeveDbContext dbContext, string userName, Guid roleId, DateTimeOffset now)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, now));
        await dbContext.SaveChangesAsync();
        return user;
    }
}
