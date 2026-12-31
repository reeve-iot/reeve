using System.Security.Claims;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Analytics;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class MultiDeviceReadPatScopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Bulk_read_drops_devices_outside_the_PAT_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Bulk_read_drops_devices_outside_the_PAT_device_scope));
        var (service, accessor, user, inScope, outOfScope) = ArrangeDevices(dbContext);

        accessor.Principal.Returns(BuildPatPrincipal(
            user.Id,
            DevicesScope(inScope),
            PermissionCodes.DevicesView));

        var result = await service.GetTypedDevicesBulkAsync(user.Id, new[] { inScope, outOfScope });

        result.Should().ContainSingle(d => d.Id == inScope,
            "the bulk read must drop devices outside the token's device filter even though the role + token grant devices.view");
        result.Should().NotContain(d => d.Id == outOfScope);
    }

    [Fact]
    public async Task Bulk_read_full_access_PAT_returns_every_requested_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Bulk_read_full_access_PAT_returns_every_requested_device));
        var (service, accessor, user, a, b) = ArrangeDevices(dbContext);

        accessor.Principal.Returns(BuildPatPrincipal(user.Id, scopeJson: null, PermissionCodes.DevicesView));

        var result = await service.GetTypedDevicesBulkAsync(user.Id, new[] { a, b });

        result.Should().HaveCount(2, "a full-access PAT sees every device its permission set allows");
    }

    [Fact]
    public async Task Bulk_read_cookie_session_returns_every_requested_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Bulk_read_cookie_session_returns_every_requested_device));
        var (service, accessor, user, a, b) = ArrangeDevices(dbContext);

        accessor.Principal.Returns((ClaimsPrincipal?)null);

        var result = await service.GetTypedDevicesBulkAsync(user.Id, new[] { a, b });

        result.Should().HaveCount(2, "cookie-session reads keep their full role-derived device visibility");
    }

    [Fact]
    public async Task Device_list_drops_devices_outside_the_PAT_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Device_list_drops_devices_outside_the_PAT_device_scope));
        var (service, accessor, user, inScope, outOfScope) = ArrangeDevices(dbContext);

        accessor.Principal.Returns(BuildPatPrincipal(
            user.Id,
            DevicesScope(inScope),
            PermissionCodes.DevicesView));

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().ContainSingle(d => d.Id == inScope,
            "the device list must drop devices outside the token's device filter even though the role + token grant devices.view");
        result.Should().NotContain(d => d.Id == outOfScope);
    }

    [Fact]
    public async Task Device_list_full_access_PAT_returns_every_visible_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Device_list_full_access_PAT_returns_every_visible_device));
        var (service, accessor, user, _, _) = ArrangeDevices(dbContext);

        accessor.Principal.Returns(BuildPatPrincipal(user.Id, scopeJson: null, PermissionCodes.DevicesView));

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().HaveCount(2, "a full-access PAT must not be narrowed by the device filter");
    }

    [Fact]
    public async Task Device_list_cookie_session_returns_every_visible_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Device_list_cookie_session_returns_every_visible_device));
        var (service, accessor, user, _, _) = ArrangeDevices(dbContext);

        accessor.Principal.Returns((ClaimsPrincipal?)null);

        var result = await service.GetTypedDevicesAsync(user.Id);

        result.Should().HaveCount(2, "cookie-session reads keep their full role-derived device visibility");
    }

    [Fact]
    public async Task Chart_data_drops_series_for_devices_outside_the_PAT_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Chart_data_drops_series_for_devices_outside_the_PAT_device_scope));
        var (service, accessor, user, inScope, outOfScope) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, DevicesScope(inScope), PermissionCodes.DevicesView));

        var request = new HistoricalChartRequest(
            Now.AddHours(-1), Now,
            [new AnalyticsSeriesConfig(inScope, "sensor.power"), new AnalyticsSeriesConfig(outOfScope, "sensor.power")]);

        var result = await service.GetChartDataAsync(user.Id, request);

        result.Series.Should().ContainSingle(s => s.LogicalDeviceId == inScope,
            "chart series for devices outside the token's device filter must be dropped");
        result.Series.Should().NotContain(s => s.LogicalDeviceId == outOfScope);
    }

    [Fact]
    public async Task Statistics_drops_rows_for_devices_outside_the_PAT_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Statistics_drops_rows_for_devices_outside_the_PAT_device_scope));
        var (service, accessor, user, inScope, outOfScope) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, DevicesScope(inScope), PermissionCodes.DevicesView));

        var request = new StatisticsRequest(
            Now.AddHours(-1), Now,
            [new AnalyticsSeriesConfig(inScope, "sensor.power"), new AnalyticsSeriesConfig(outOfScope, "sensor.power")],
            ["max"]);

        var result = await service.GetStatisticsAsync(user.Id, request);

        result.Rows.Should().ContainSingle(r => r.LogicalDeviceId == inScope,
            "statistics rows for devices outside the token's device filter must be dropped");
        result.Rows.Should().NotContain(r => r.LogicalDeviceId == outOfScope);
        result.Rows.Single().Max.Should().Be(42.0);
    }

    [Fact]
    public async Task Numeric_property_picker_drops_devices_outside_the_PAT_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Numeric_property_picker_drops_devices_outside_the_PAT_device_scope));
        var (service, accessor, user, inScope, outOfScope) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, DevicesScope(inScope), PermissionCodes.DevicesView));

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().NotBeEmpty().And.OnlyContain(p => p.LogicalDeviceId == inScope);
        result.Should().NotBeEmpty("the in-scope device's own numeric capability must survive the filter");
        result.Should().NotContain(p => p.LogicalDeviceId == outOfScope);
    }

    [Fact]
    public async Task Numeric_property_picker_full_access_PAT_sees_every_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Numeric_property_picker_full_access_PAT_sees_every_device));
        var (service, accessor, user, inScope, outOfScope) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, scopeJson: null, PermissionCodes.DevicesView));

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Select(p => p.LogicalDeviceId).Distinct().Should().BeEquivalentTo(new[] { inScope, outOfScope });
    }

    [Fact]
    public async Task Chart_data_full_access_PAT_keeps_every_series()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Chart_data_full_access_PAT_keeps_every_series));
        var (service, accessor, user, a, b) = ArrangeAnalytics(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, scopeJson: null, PermissionCodes.DevicesView));

        var request = new HistoricalChartRequest(
            Now.AddHours(-1), Now,
            [new AnalyticsSeriesConfig(a, "sensor.power"), new AnalyticsSeriesConfig(b, "sensor.power")]);

        var result = await service.GetChartDataAsync(user.Id, request);

        result.Series.Should().HaveCount(2, "a full-access PAT must not be over-restricted on analytics");
    }

    private static (DeviceService Service, ICurrentUserAccessor Accessor, User User, Guid InScope, Guid OutOfScope) ArrangeDevices(
        ReeveDbContext dbContext)
    {
        var clock = new TestClock(Now);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authz = new AuthorizationService(
            dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock, currentUserAccessor: accessor, patScopeFilter: new PatScopeFilter(dbContext, Substitute.For<IAuditWriter>()));

        var user = CreateHouseholdMember(dbContext);
        accessor.UserId.Returns(user.Id);

        var inScope = Guid.NewGuid();
        var outOfScope = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, inScope, "0xINSCOPE01", "Living Room Light", "Light", null, DeviceAvailability.Online, Now);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, outOfScope, "0xOUTSCOPE1", "Bedroom Light", "Light", null, DeviceAvailability.Online, Now);
        dbContext.SaveChanges();

        var service = new DeviceService(
            dbContext,
            clock,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IDeviceRealtimeNotifier>(),
            TestDomainMetrics.Create(),
            TestCommandLogs.For(dbContext),
            authorizationService: authz,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(dbContext, authz, accessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), liveStates: new FakeLiveDeviceStates(), pluginConfig: PluginViews.Over(dbContext));

        return (service, accessor, user, inScope, outOfScope);
    }

    private static (AnalyticsService Service, ICurrentUserAccessor Accessor, User User, Guid InScope, Guid OutOfScope) ArrangeAnalytics(
        ReeveDbContext dbContext)
    {
        var clock = new TestClock(Now);
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authz = new AuthorizationService(
            dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock, currentUserAccessor: accessor, patScopeFilter: new PatScopeFilter(dbContext, Substitute.For<IAuditWriter>()));

        var user = CreateHouseholdMember(dbContext);
        accessor.UserId.Returns(user.Id);

        var inScope = Guid.NewGuid();
        var outOfScope = Guid.NewGuid();
        foreach (var (id, ext, name) in new[] { (inScope, "0xCANINSC0", "In-scope Meter"), (outOfScope, "0xCANOUTSC", "Out-of-scope Meter") })
        {
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, id, ext, name, "Sensor", null, DeviceAvailability.Online, Now);
            dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.power", "Power", false, "W"));
            dbContext.TelemetrySamples.Add(
                new TelemetrySample(Guid.NewGuid(), device.Id, Now.AddMinutes(-10), "sensor.power", 42.0, null, null, "watt", "normal"));
        }
        dbContext.SaveChanges();

        var service = new AnalyticsService(
            dbContext, TestAccessContexts.Create(dbContext, authz, accessor), selector, hourlyQueries, TestAnalyticsMetrics.Create(),
            authorizationService: authz, currentUserAccessor: accessor);
        return (service, accessor, user, inScope, outOfScope);
    }

    private static User CreateHouseholdMember(ReeveDbContext dbContext)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, Now));
        dbContext.SaveChanges();
        return user;
    }

    private static string DevicesScope(params Guid[] deviceIds) =>
        PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = deviceIds }));

    private static ClaimsPrincipal BuildPatPrincipal(Guid userId, string? scopeJson, params string[] permissionCodes)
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
        if (scopeJson is not null)
        {
            claims.Add(new Claim(PatScopeClaims.ScopeJsonClaim, scopeJson));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, PatAuthenticationDefaults.SchemeName));
    }
}
