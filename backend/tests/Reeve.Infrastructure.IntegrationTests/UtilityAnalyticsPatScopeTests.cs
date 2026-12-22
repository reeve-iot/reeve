using System.Security.Claims;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Analytics;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class UtilityAnalyticsPatScopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Analytics_numeric_properties_hidden_from_PAT_without_devices_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Analytics_numeric_properties_hidden_from_PAT_without_devices_view));
        var (service, accessor, user) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.UtilityView));

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().BeEmpty("a PAT scoped without devices.view must not enumerate device properties even though the user's role grants devices.view");
    }

    [Fact]
    public async Task Analytics_numeric_properties_visible_to_PAT_with_devices_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Analytics_numeric_properties_visible_to_PAT_with_devices_view));
        var (service, accessor, user) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.DevicesView));

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().NotBeEmpty("a PAT scoped to include devices.view must not be over-restricted");
    }

    [Fact]
    public async Task Utility_available_properties_hidden_from_PAT_without_devices_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Utility_available_properties_hidden_from_PAT_without_devices_view));
        var (service, accessor, user) = ArrangeUtilityMeter(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.UtilityView));

        var result = await service.GetAvailablePropertiesAsync(user.Id);

        result.Should().BeEmpty("a PAT scoped without devices.view must not enumerate meter-source properties even though the user's role grants devices.view");
    }

    [Fact]
    public async Task Utility_available_properties_visible_to_PAT_with_devices_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Utility_available_properties_visible_to_PAT_with_devices_view));
        var (service, accessor, user) = ArrangeUtilityMeter(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.DevicesView));

        var result = await service.GetAvailablePropertiesAsync(user.Id);

        result.Should().NotBeEmpty("a PAT scoped to include devices.view must not be over-restricted");
    }

    private static (AnalyticsService Service, ICurrentUserAccessor Accessor, User User) ArrangeAnalytics(ReeveDbContext dbContext)
    {
        var clock = new TestClock(Now);
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authz = new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock, currentUserAccessor: accessor);

        var user = SeedHouseholdMemberWithNumericDevice(dbContext);
        accessor.UserId.Returns(user.Id);

        var service = new AnalyticsService(
            dbContext, TestAccessContexts.Create(dbContext, authz, accessor), selector, hourlyQueries, TestAnalyticsMetrics.Create(),
            authorizationService: authz, currentUserAccessor: accessor);
        return (service, accessor, user);
    }

    private static (UtilityMeterService Service, ICurrentUserAccessor Accessor, User User) ArrangeUtilityMeter(ReeveDbContext dbContext)
    {
        var clock = new TestClock(Now);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authz = new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock, currentUserAccessor: accessor);

        var user = SeedHouseholdMemberWithNumericDevice(dbContext);
        accessor.UserId.Returns(user.Id);

        var service = new UtilityMeterService(
            dbContext, clock, TestAccessContexts.Create(dbContext, authz, accessor),
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            new PluginDeletionMeterSourceGuard(dbContext, new Lazy<Reeve.Cluster.IClusterSlots>(() => Substitute.For<Reeve.Cluster.IClusterSlots>())));
        return (service, accessor, user);
    }

    private static User SeedHouseholdMemberWithNumericDevice(ReeveDbContext dbContext)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, Now));

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xPATSCOPE01", "Power Meter Source", "Sensor", null, DeviceAvailability.Online, Now);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.power", "Power", false, "W"));
        dbContext.SaveChanges();
        return user;
    }

    private static ClaimsPrincipal BuildPatPrincipal(Guid userId, params string[] permissionCodes)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
        };
        foreach (var code in permissionCodes)
        {
            claims.Add(new Claim(AuthenticationConstants.PermissionsClaim, code));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, PatAuthenticationDefaults.SchemeName));
    }
}
