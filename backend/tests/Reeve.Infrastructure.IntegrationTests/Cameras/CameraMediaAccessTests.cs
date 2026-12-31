using System.Data.Common;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Cameras;

[Collection("InfrastructureIntegration")]
public sealed class CameraMediaAccessTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Returns_the_routing_a_media_request_needs_and_nothing_else()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Returns_the_routing_a_media_request_needs_and_nothing_else));
        var (access, userId, deviceId, instanceId) = Arrange(dbContext, "Camera", "camera-1");

        var route = await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        route.Should().NotBeNull();
        route!.PluginInstanceId.Should().Be(instanceId);
        route.ExternalId.Should().Be("camera-1");
        route.DeviceType.Should().Be(DeviceType.Camera);
    }

    [Fact]
    public async Task Refuses_a_user_the_camera_is_hidden_from()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Refuses_a_user_the_camera_is_hidden_from));
        var (access, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1");
        (await access.ResolveAsync(userId, deviceId, CancellationToken.None)).Should().NotBeNull();
        dbContext.DeviceAccessOverrides.Add(
            new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, Now));
        dbContext.SaveChanges();

        var act = async () => await NewAccess(dbContext).ResolveAsync(userId, deviceId, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task Refuses_a_camera_outside_the_tokens_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Refuses_a_camera_outside_the_tokens_device_scope));
        var (_, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1");
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(userId);
        accessor.Principal.Returns(PatPrincipal(userId, DevicesScope(Guid.NewGuid())));
        var access = NewAccess(dbContext, accessor);
        var act = async () => await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task Admits_a_camera_the_token_is_scoped_to()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Admits_a_camera_the_token_is_scoped_to));
        var (_, userId, deviceId, instanceId) = Arrange(dbContext, "Camera", "camera-1");
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(userId);
        accessor.Principal.Returns(PatPrincipal(userId, DevicesScope(deviceId)));
        var access = NewAccess(dbContext, accessor);
        var route = await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        route.Should().NotBeNull();
        route!.PluginInstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task Reports_a_missing_device_as_missing()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Reports_a_missing_device_as_missing));
        var (access, userId, _, _) = Arrange(dbContext, "Camera", "camera-1");

        var act = async () => await access.ResolveAsync(userId, Guid.NewGuid(), CancellationToken.None);

        await act.Should().ThrowAsync<DeviceNotFoundException>();
    }

    [Fact]
    public async Task Returns_null_for_a_device_that_is_not_a_camera()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Returns_null_for_a_device_that_is_not_a_camera));
        var (access, userId, lightId, _) = Arrange(dbContext, "Light", "light-1");

        var route = await access.ResolveAsync(userId, lightId, CancellationToken.None);

        route.Should().BeNull();
    }

    [Fact]
    public async Task Returns_null_when_the_camera_has_no_active_source()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Returns_null_when_the_camera_has_no_active_source));
        var (access, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1", DeviceAvailability.Offline);

        var route = await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        route.Should().BeNull();
    }

    [Fact]
    public async Task A_second_picture_reads_no_device_from_the_database()
    {
        var counter = new SqlCounter();
        using var dbContext = TestDbContextFactory.Create(
            nameof(A_second_picture_reads_no_device_from_the_database),
            interceptors: [counter]);
        var (access, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1");
        await access.ResolveAsync(userId, deviceId, CancellationToken.None);
        counter.Sql.Should().Contain(sql => sql.Contains("logical_devices", StringComparison.OrdinalIgnoreCase));
        counter.Clear();

        var route = await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        route.Should().NotBeNull();
        counter.Sql.Should().NotContain(sql => sql.Contains("logical_devices", StringComparison.OrdinalIgnoreCase));
        counter.Sql.Should().NotContain(sql => sql.Contains("device_sources", StringComparison.OrdinalIgnoreCase));
        counter.Sql.Should().NotContain(sql => sql.Contains("device_command_logs", StringComparison.OrdinalIgnoreCase));
        counter.Sql.Should().NotContain(sql => sql.Contains("plugin_instances", StringComparison.OrdinalIgnoreCase));
        counter.Sql.Should().NotContain(sql => sql.Contains("user_presence_devices", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_viewer_who_lost_the_right_is_refused_with_a_held_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_viewer_who_lost_the_right_is_refused_with_a_held_view));
        var (_, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1");
        var views = Views(dbContext);
        (await NewAccess(dbContext, views: views).ResolveAsync(userId, deviceId, CancellationToken.None)).Should().NotBeNull();
        dbContext.DeviceAccessOverrides.Add(
            new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, Now));
        dbContext.SaveChanges();

        var act = async () => await NewAccess(dbContext, views: views).ResolveAsync(userId, deviceId, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task A_token_outside_its_scope_is_refused_with_a_held_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_token_outside_its_scope_is_refused_with_a_held_view));
        var (_, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1");
        var views = Views(dbContext);
        (await NewAccess(dbContext, views: views).ResolveAsync(userId, deviceId, CancellationToken.None)).Should().NotBeNull();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(userId);
        accessor.Principal.Returns(PatPrincipal(userId, DevicesScope(Guid.NewGuid())));

        var act = async () => await NewAccess(dbContext, accessor, views).ResolveAsync(userId, deviceId, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task A_viewer_whose_time_window_ended_is_refused_with_a_held_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_viewer_whose_time_window_ended_is_refused_with_a_held_view));
        var (_, userId, deviceId, _) = Arrange(dbContext, "Camera", "camera-1");
        dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
            Guid.NewGuid(), userId, deviceId, Now.DayOfWeek, new TimeOnly(8, 0), new TimeOnly(16, 0)));
        dbContext.SaveChanges();
        var views = Views(dbContext);
        var clock = new TestClock(Now);
        var access = NewAccess(dbContext, views: views, clock: clock);
        (await access.ResolveAsync(userId, deviceId, CancellationToken.None)).Should().NotBeNull();
        clock.UtcNow = Now.AddDays(1);

        var act = async () => await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task A_camera_created_on_another_replica_is_found()
    {
        var counter = new SqlCounter();
        using var dbContext = TestDbContextFactory.Create(
            nameof(A_camera_created_on_another_replica_is_found),
            interceptors: [counter]);
        var (_, userId, firstId, _) = Arrange(dbContext, "Camera", "camera-1");
        var access = NewAccess(dbContext, views: Views(dbContext));
        await access.ResolveAsync(userId, firstId, CancellationToken.None);
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        using (var elsewhere = TestDbContextFactory.Create(nameof(A_camera_created_on_another_replica_is_found), ensureFresh: false))
        {
            LogicalDeviceTestBuilder.AddLogicalDevice(
                elsewhere, deviceId, "camera-2", "Back Door", "Camera", null, DeviceAvailability.Online, Now, pluginInstanceId: instanceId);
            elsewhere.SaveChanges();
        }

        counter.Clear();

        var route = await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        route!.PluginInstanceId.Should().Be(instanceId);
        counter.Sql.Should().ContainSingle(sql => sql.Contains("logical_devices", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_picture_follows_a_switch_once_the_hint_arrives()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_picture_follows_a_switch_once_the_hint_arrives));
        var (_, userId, deviceId, firstInstance) = Arrange(dbContext, "Camera", "camera-1");
        var secondInstance = Guid.NewGuid();
        using (var elsewhere = TestDbContextFactory.Create(nameof(The_picture_follows_a_switch_once_the_hint_arrives), ensureFresh: false))
        {
            elsewhere.SeedPluginInstance(secondInstance);
            var device = elsewhere.LogicalDevices.Include(entity => entity.Sources).Single(entity => entity.Id == deviceId);
            var second = new DeviceSource(secondInstance, "camera-2", "Camera", null, Now);
            device.AttachSource(second, Now);
            elsewhere.DeviceSources.Add(second);
            elsewhere.SaveChanges();
        }

        var bus = new FakeClusterBus();
        var access = NewAccess(dbContext, views: Views(dbContext, bus));
        (await access.ResolveAsync(userId, deviceId, CancellationToken.None))!.PluginInstanceId.Should().Be(firstInstance);
        using (var elsewhere = TestDbContextFactory.Create(nameof(The_picture_follows_a_switch_once_the_hint_arrives), ensureFresh: false))
        {
            var device = elsewhere.LogicalDevices.Include(entity => entity.Sources).Single(entity => entity.Id == deviceId);
            device.RecordSourceHealth(device.Sources.Single(source => source.PluginInstanceId == firstInstance).Id, SourceHealth.Offline, Now);
            elsewhere.SaveChanges();
        }

        await bus.DeliverAsync(ClusterChannels.DeviceIngestViewChanged, new DeviceIngestViewInvalidation([deviceId], []));
        var route = await access.ResolveAsync(userId, deviceId, CancellationToken.None);

        route!.PluginInstanceId.Should().Be(secondInstance);
        route.ExternalId.Should().Be("camera-2");
    }

    private static (ICameraMediaAccess Access, Guid UserId, Guid DeviceId, Guid InstanceId) Arrange(
        ReeveDbContext dbContext,
        string deviceType,
        string externalId,
        DeviceAvailability availability = DeviceAvailability.Online)
    {
        var clock = new TestClock(Now);
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, Now));
        dbContext.SaveChanges();

        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, externalId, "Front Door", deviceType, null, availability, Now, pluginInstanceId: instanceId);
        dbContext.SaveChanges();

        return (NewAccess(dbContext), user.Id, deviceId, instanceId);
    }

    private static DeviceIngestViewCache Views(ReeveDbContext dbContext, FakeClusterBus? bus = null) =>
        new(
            (id, cancellationToken) => DeviceIngestView.LoadAsync(dbContext, id, cancellationToken),
            new TestClock(Now),
            bus ?? new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new FakeDeviceView());

    private static ICameraMediaAccess NewAccess(
        ReeveDbContext dbContext, ICurrentUserAccessor? accessor = null, DeviceIngestViewCache? views = null, TestClock? clock = null)
    {
        clock ??= new TestClock(Now);
        accessor ??= Substitute.For<ICurrentUserAccessor>();
        var authz = new AuthorizationService(
            dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext),
            clock,
            currentUserAccessor: accessor,
            patScopeFilter: new PatScopeFilter(dbContext, Substitute.For<IAuditWriter>()));
        var accessContexts = TestAccessContexts.CreateOverStateLoadedNow(dbContext,
            authz, accessor);

        return new CameraMediaAccess(views ?? Views(dbContext), accessContexts, clock, new FakeLiveDeviceStates());
    }

    private static string DevicesScope(params Guid[] deviceIds) =>
        PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = deviceIds }));

    private static ClaimsPrincipal PatPrincipal(Guid userId, string scopeJson) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
            new Claim(AuthenticationConstants.PermissionsClaim, PermissionCodes.DevicesView),
            new Claim(PatScopeClaims.ScopeJsonClaim, scopeJson),
        ],
        PatAuthenticationDefaults.SchemeName));

    private sealed class SqlCounter : DbCommandInterceptor
    {
        private readonly List<string> sql = [];

        public IReadOnlyList<string> Sql
        {
            get
            {
                lock (sql)
                {
                    return sql.ToArray();
                }
            }
        }

        public void Clear()
        {
            lock (sql)
            {
                sql.Clear();
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command.CommandText);
            return ValueTask.FromResult(result);
        }

        private void Record(string commandText)
        {
            lock (sql)
            {
                sql.Add(commandText);
            }
        }
    }
}
