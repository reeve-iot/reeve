using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AuthorizationServiceTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();

    public AuthorizationServiceTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task GetPermissionCodesAsync_returns_distinct_permission_codes_from_assigned_roles()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetPermissionCodesAsync_returns_distinct_permission_codes_from_assigned_roles));
        var user = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, false);

        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);
        var permissions = await service.GetPermissionCodesAsync(user.Id);

        permissions.Should().Contain(new[] { "devices.view", "devices.control", "users.manage" });
        permissions.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task GetEffectiveDeviceAccessAsync_applies_view_only_override_over_default_role_permissions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetEffectiveDeviceAccessAsync_applies_view_only_override_over_default_role_permissions));
        var user = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, false);
        var deviceId = Guid.NewGuid();

        dbContext.Users.Add(user);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/device-1", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, deviceId, DeviceAccessOverrideMode.ViewOnly, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);
        var access = await service.GetEffectiveDeviceAccessAsync(user.Id, deviceId);

        access.CanView.Should().BeTrue();
        access.CanControl.Should().BeFalse();
        access.ResolutionSource.Should().Be("ViewOnlyOverride");
        access.OverrideMode.Should().Be(nameof(DeviceAccessOverrideMode.ViewOnly));
    }

    [Fact]
    public async Task GetEffectiveDeviceAccessAsync_applies_hidden_override()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetEffectiveDeviceAccessAsync_applies_hidden_override));
        var user = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, false);
        var deviceId = Guid.NewGuid();

        dbContext.Users.Add(user);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/device-2", "Sensor", "Sensor", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);
        var access = await service.GetEffectiveDeviceAccessAsync(user.Id, deviceId);

        access.CanView.Should().BeFalse();
        access.CanControl.Should().BeFalse();
        access.ResolutionSource.Should().Be("HiddenOverride");
        access.OverrideMode.Should().Be(nameof(DeviceAccessOverrideMode.Hidden));
    }

    [Fact]
    public async Task GetEffectiveDeviceAccessAsync_uses_role_permissions_when_no_override_exists()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetEffectiveDeviceAccessAsync_uses_role_permissions_when_no_override_exists));
        var user = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, false);
        var deviceId = Guid.NewGuid();

        dbContext.Users.Add(user);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/device-3", "Plug", "Switch", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);
        var access = await service.GetEffectiveDeviceAccessAsync(user.Id, deviceId);

        access.CanView.Should().BeTrue();
        access.CanControl.Should().BeTrue();
        access.ResolutionSource.Should().Be("RolePermissions");
        access.OverrideMode.Should().BeNull();
    }

    private static async Task<User> AddUserWithRoleAsync(ReeveDbContext dbContext, string name, Guid roleId, bool isBuiltInAdministrator = false)
    {
        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", UserStatus.Active, isBuiltInAdministrator);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task EnsureCanManageTargetUser_non_admin_managing_an_administrator_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUser_non_admin_managing_an_administrator_throws));
        var actor = await AddUserWithRoleAsync(dbContext, "manager", SeedIds.HouseholdMemberRoleId);
        var admin = await AddUserWithRoleAsync(dbContext, "admin", SeedIds.AdministratorRoleId);
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var act = async () => await service.EnsureCanManageTargetUserAsync(actor.Id, admin.Id);

        await act.Should().ThrowAsync<Reeve.Application.Authorization.UserManagementForbiddenException>(
            because: "a non-system-admin must never administer (reset password / clear MFA / delete) a system administrator");
    }

    [Fact]
    public async Task EnsureCanManageTargetUser_system_admin_managing_another_administrator_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUser_system_admin_managing_another_administrator_throws));
        var actor = await AddUserWithRoleAsync(dbContext, "superadmin", SeedIds.AdministratorRoleId);
        var admin = await AddUserWithRoleAsync(dbContext, "otheradmin", SeedIds.AdministratorRoleId);
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var act = async () => await service.EnsureCanManageTargetUserAsync(actor.Id, admin.Id);

        await act.Should().ThrowAsync<Reeve.Application.Authorization.UserManagementForbiddenException>(
            because: "one administrator must not be able to clear another administrator's second factor");
    }

    [Fact]
    public async Task EnsureCanManageTargetUser_built_in_admin_managing_an_administrator_is_allowed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUser_built_in_admin_managing_an_administrator_is_allowed));
        var actor = await AddUserWithRoleAsync(dbContext, "bootstrap", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var admin = await AddUserWithRoleAsync(dbContext, "otheradmin", SeedIds.AdministratorRoleId);
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var act = async () => await service.EnsureCanManageTargetUserAsync(actor.Id, admin.Id);

        await act.Should().NotThrowAsync(because: "the built-in administrator is the one account above the ceiling");
    }

    [Fact]
    public async Task EnsureCanManageTargetUser_managing_self_is_allowed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUser_managing_self_is_allowed));
        var actor = await AddUserWithRoleAsync(dbContext, "selfmanager", SeedIds.HouseholdMemberRoleId);
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var act = async () => await service.EnsureCanManageTargetUserAsync(actor.Id, actor.Id);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task EnsureCanManageTargetUser_non_admin_managing_a_same_tier_peer_is_allowed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUser_non_admin_managing_a_same_tier_peer_is_allowed));
        var actor = await AddUserWithRoleAsync(dbContext, "manager", SeedIds.HouseholdMemberRoleId);
        var peer = await AddUserWithRoleAsync(dbContext, "peer", SeedIds.HouseholdMemberRoleId);
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var act = async () => await service.EnsureCanManageTargetUserAsync(actor.Id, peer.Id);

        await act.Should().NotThrowAsync(because: "the target holds no permission beyond the actor's grantable set");
    }

    [Theory]
    [InlineData(2026, 1, 13, 2, true, "Tue 02:00 UTC = Mon 21:00 New York is inside the Monday crossing-midnight window")]
    [InlineData(2026, 1, 12, 21, false, "Mon 21:00 UTC = Mon 16:00 New York is outside the window (UTC would wrongly include it)")]
    [InlineData(2026, 1, 13, 10, true, "Tue 10:00 UTC = Tue 05:00 New York is the after-midnight part of the Monday window")]
    [InlineData(2026, 1, 12, 10, false, "Mon 10:00 UTC = Mon 05:00 New York belongs to Sunday's night, not Monday's")]
    [InlineData(2026, 1, 13, 11, false, "Tue 11:00 UTC = Tue 06:00 New York is the window's exclusive end")]
    public async Task GetAccessibleDevicesFilterAsync_evaluates_crossing_midnight_windows_in_home_local_time(
        int utcYear, int utcMonth, int utcDay, int utcHour, bool expectedAccessible, string because)
    {
        using var dbContext = TestDbContextFactory.Create(
            $"{nameof(GetAccessibleDevicesFilterAsync_evaluates_crossing_midnight_windows_in_home_local_time)}_{utcDay}_{utcHour}");

        var home = await dbContext.Homes.SingleAsync(h => h.Id == SeedIds.HomeId);
        home.SetTimeZone("America/New_York");

        var user = await AddUserWithRoleAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId);

        var restrictedDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, restrictedDeviceId, "zigbee/restricted", "Gate", "Switch", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
            Guid.NewGuid(), user.Id, restrictedDeviceId, DayOfWeek.Monday, new TimeOnly(20, 0), new TimeOnly(6, 0)));

        var openDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, openDeviceId, "zigbee/open", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);

        await dbContext.SaveChangesAsync();

        var instant = new DateTimeOffset(utcYear, utcMonth, utcDay, utcHour, 0, 0, TimeSpan.Zero);
        _clock.UtcNow.Returns(instant);

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var filter = await service.GetAccessibleDevicesFilterAsync(user.Id);
        var visibleIds = await dbContext.LogicalDevices.Where(filter).Select(d => d.Id).ToListAsync();

        visibleIds.Should().Contain(openDeviceId, because: "a device with no time window is always visible to a base-view user");
        visibleIds.Contains(restrictedDeviceId).Should().Be(expectedAccessible, because);

        var pointAccess = await service.GetEffectiveDeviceAccessAsync(user.Id, restrictedDeviceId);
        pointAccess.CanView.Should().Be(expectedAccessible, because: "GetEffectiveDeviceAccessAsync and GetAccessibleDevicesFilterAsync must resolve the same window identically");
        pointAccess.IsTimeRestricted.Should().BeTrue();
        pointAccess.IsWithinAllowedWindow.Should().Be(expectedAccessible);
    }

    [Fact]
    public async Task Another_members_presence_device_is_withheld_from_a_reader_without_a_location_permission()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Another_members_presence_device_is_withheld_from_a_reader_without_a_location_permission));
        var guest = await AddUserWithRoleAsync(dbContext, "guest", SeedIds.GuestRoleId);
        var member = await AddUserWithRoleAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId);
        dbContext.Permissions.Add(new Permission(
            SeedIds.PermissionLocationsViewId, PermissionCodes.LocationsView, "View household locations", "Allows seeing where household members are.", true));
        dbContext.RolePermissions.Add(new RolePermission(SeedIds.HouseholdMemberRoleId, SeedIds.PermissionLocationsViewId));
        var now = DateTimeOffset.UtcNow;
        var membersPhone = Guid.NewGuid();
        var membersCar = Guid.NewGuid();
        var guestsPhone = Guid.NewGuid();
        var lamp = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, membersPhone, $"phone_{member.Id}_default", "Member Phone", "Phone", null, DeviceAvailability.Online, now);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, membersCar, $"car_{member.Id}_default", "Member Car", "Car", null, DeviceAvailability.Online, now);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, guestsPhone, $"phone_{guest.Id}_default", "Guest Phone", "Phone", null, DeviceAvailability.Online, now);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, lamp, "zigbee/presence-lamp", "Lamp", "Light", null, DeviceAvailability.Online, now);
        dbContext.UserPresenceDevices.Add(new UserPresenceDevice(membersPhone, member.Id, DeviceKind.Phone, null));
        dbContext.UserPresenceDevices.Add(new UserPresenceDevice(membersCar, member.Id, DeviceKind.Car, null));
        dbContext.UserPresenceDevices.Add(new UserPresenceDevice(guestsPhone, guest.Id, DeviceKind.Phone, null));
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(guest.Id, membersCar, DeviceAccessOverrideMode.ViewOnly, now));
        await dbContext.SaveChangesAsync();
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var guestSees = await dbContext.LogicalDevices.Where(await service.GetAccessibleDevicesFilterAsync(guest.Id)).Select(d => d.Id).ToListAsync();
        var guestSeesIgnoringWindows = await dbContext.LogicalDevices
            .Where(await service.GetAccessibleDevicesFilterIgnoringTimeWindowsAsync(guest.Id)).Select(d => d.Id).ToListAsync();
        var memberSees = await dbContext.LogicalDevices.Where(await service.GetAccessibleDevicesFilterAsync(member.Id)).Select(d => d.Id).ToListAsync();

        guestSees.Should().Contain([lamp, guestsPhone, membersCar]).And.NotContain(membersPhone);
        guestSeesIgnoringWindows.Should().Contain([lamp, guestsPhone, membersCar]).And.NotContain(membersPhone);
        memberSees.Should().Contain([lamp, guestsPhone, membersPhone, membersCar]);
        (await service.GetEffectiveDeviceAccessAsync(guest.Id, membersPhone)).CanView.Should().BeFalse();
        (await service.GetEffectiveDeviceAccessAsync(guest.Id, guestsPhone)).CanView.Should().BeTrue();
        (await service.GetEffectiveDeviceAccessAsync(member.Id, guestsPhone)).CanView.Should().BeTrue();
    }

    [Fact]
    public async Task A_household_time_zone_this_host_cannot_resolve_denies_every_time_windowed_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_household_time_zone_this_host_cannot_resolve_denies_every_time_windowed_device));
        var home = await dbContext.Homes.SingleAsync(h => h.Id == SeedIds.HomeId);
        home.SetTimeZone($"Not/Zone_{Guid.NewGuid():N}");
        var user = await AddUserWithRoleAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId);
        var restrictedDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, restrictedDeviceId, "zigbee/restricted", "Gate", "Switch", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), user.Id, restrictedDeviceId, day, new TimeOnly(0, 0), new TimeOnly(23, 59)));
            dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), user.Id, restrictedDeviceId, day, new TimeOnly(23, 59), new TimeOnly(0, 1)));
        }

        var openDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, openDeviceId, "zigbee/open", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync();
        var logger = new RecordingLogger<Reeve.Infrastructure.Authentication.AuthorizationService>();
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock, logger);

        var visibleIds = await dbContext.LogicalDevices.Where(await service.GetAccessibleDevicesFilterAsync(user.Id)).Select(d => d.Id).ToListAsync();
        var pointAccess = await service.GetEffectiveDeviceAccessAsync(user.Id, restrictedDeviceId);
        await service.GetEffectiveDeviceAccessAsync(user.Id, restrictedDeviceId);

        visibleIds.Should().Contain(openDeviceId);
        visibleIds.Should().NotContain(restrictedDeviceId);
        pointAccess.CanView.Should().BeFalse();
        pointAccess.IsWithinAllowedWindow.Should().BeFalse();
        logger.Errors.Should().ContainSingle("a zone that stays unresolvable is reported once, not on every check");
    }

    [Theory]
    [InlineData(DayOfWeek.Saturday, 22, 6, 11, 5, 0, true)]
    [InlineData(DayOfWeek.Saturday, 22, 6, 10, 5, 0, false)]
    [InlineData(DayOfWeek.Sunday, 22, 6, 12, 5, 0, true)]
    [InlineData(DayOfWeek.Sunday, 22, 6, 11, 5, 0, false)]
    [InlineData(DayOfWeek.Sunday, 22, 6, 12, 6, 0, false)]
    [InlineData(DayOfWeek.Sunday, 22, 6, 11, 22, 0, true)]
    [InlineData(DayOfWeek.Monday, 22, 0, 12, 23, 59, true)]
    [InlineData(DayOfWeek.Monday, 22, 0, 13, 0, 0, false)]
    [InlineData(DayOfWeek.Monday, 22, 0, 12, 0, 0, false)]
    public async Task The_device_filter_and_the_point_check_agree_across_the_week_wrap_and_a_midnight_end(
        DayOfWeek windowDay, int startHour, int endHour, int utcDay, int utcHour, int utcMinute, bool expectedAccessible)
    {
        using var dbContext = TestDbContextFactory.Create(
            $"{nameof(The_device_filter_and_the_point_check_agree_across_the_week_wrap_and_a_midnight_end)}_{windowDay}_{endHour}_{utcDay}_{utcHour}_{utcMinute}");
        var home = await dbContext.Homes.SingleAsync(h => h.Id == SeedIds.HomeId);
        home.SetTimeZone("Etc/UTC");
        var user = await AddUserWithRoleAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId);
        var restrictedDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, restrictedDeviceId, "zigbee/restricted", "Gate", "Switch", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
            Guid.NewGuid(), user.Id, restrictedDeviceId, windowDay, new TimeOnly(startHour, 0), new TimeOnly(endHour, 0)));
        await dbContext.SaveChangesAsync();
        _clock.UtcNow.Returns(new DateTimeOffset(2026, 1, utcDay, utcHour, utcMinute, 0, TimeSpan.Zero));
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var visibleIds = await dbContext.LogicalDevices.Where(await service.GetAccessibleDevicesFilterAsync(user.Id)).Select(d => d.Id).ToListAsync();
        var pointAccess = await service.GetEffectiveDeviceAccessAsync(user.Id, restrictedDeviceId);

        visibleIds.Contains(restrictedDeviceId).Should().Be(expectedAccessible);
        pointAccess.CanView.Should().Be(expectedAccessible);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Enqueue(formatter(state, exception));
            }
        }
    }
}
