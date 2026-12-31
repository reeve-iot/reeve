using System.Diagnostics.Metrics;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceServiceHiddenDeviceReadTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly IAdapterSessionPresence presence = Substitute.For<IAdapterSessionPresence>();
    private readonly SettableConfigView<DeploymentState> deployments = new(DeploymentStates.Of());
    private readonly ICurrentUserAccessor accessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService scope = Substitute.For<IAuthorizationService>();
    private readonly Guid userId = Guid.NewGuid();

    public DeviceServiceHiddenDeviceReadTests()
    {
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(AdapterSessionReading.Present);
        accessor.Principal.Returns((ClaimsPrincipal?)null);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task The_detail_of_a_hidden_device_answers_not_found_like_a_missing_one_and_a_visible_one_is_read()
    {
        await SeedViewerAsync();
        var visible = await SeedLightAsync();
        var hidden = await SeedLightAsync();
        await HideAsync(hidden);
        var service = CreateService();

        (await service.GetTypedDeviceAsync(userId, visible)).Id.Should().Be(visible);
        await FluentActions.Awaiting(() => service.GetTypedDeviceAsync(userId, hidden))
            .Should().ThrowExactlyAsync<DeviceNotFoundException>();
        await FluentActions.Awaiting(() => service.GetTypedDeviceAsync(userId, Guid.NewGuid()))
            .Should().ThrowExactlyAsync<DeviceNotFoundException>();
    }

    [Fact]
    public async Task The_history_of_a_hidden_device_answers_not_found_like_a_missing_one_and_a_visible_one_is_read()
    {
        await SeedViewerAsync();
        var visible = await SeedLightAsync();
        var hidden = await SeedLightAsync();
        await HideAsync(hidden);
        var service = CreateService();
        var query = new DeviceHistoryQuery();

        (await service.GetDeviceHistoryAsync(userId, visible, query)).Should().NotBeNull();
        await FluentActions.Awaiting(() => service.GetDeviceHistoryAsync(userId, hidden, query))
            .Should().ThrowExactlyAsync<DeviceNotFoundException>();
        await FluentActions.Awaiting(() => service.GetDeviceHistoryAsync(userId, Guid.NewGuid(), query))
            .Should().ThrowExactlyAsync<DeviceNotFoundException>();
    }

    [Fact]
    public async Task A_token_scoped_away_from_a_device_reads_its_detail_and_history_as_not_found_and_reads_the_device_it_covers()
    {
        await SeedViewerAsync();
        var covered = await SeedLightAsync();
        var outside = await SeedLightAsync();
        accessor.Principal.Returns(new ClaimsPrincipal(new ClaimsIdentity("pat")));
        scope.FilterDevicesWithinPatScopeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)call.Arg<IReadOnlyCollection<Guid>>().Where(id => id == covered).ToHashSet());
        var service = CreateService();
        var query = new DeviceHistoryQuery();

        (await service.GetTypedDeviceAsync(userId, covered)).Id.Should().Be(covered);
        (await service.GetDeviceHistoryAsync(userId, covered, query)).Should().NotBeNull();
        await FluentActions.Awaiting(() => service.GetTypedDeviceAsync(userId, outside))
            .Should().ThrowExactlyAsync<DeviceNotFoundException>();
        await FluentActions.Awaiting(() => service.GetDeviceHistoryAsync(userId, outside, query))
            .Should().ThrowExactlyAsync<DeviceNotFoundException>();
    }

    private DeviceService CreateService()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var authorization = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        return new DeviceService(
            db,
            clock,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IDeviceRealtimeNotifier>(),
            new DomainMetrics(new NoOpMeterFactory()),
            RecordingCommandLogStore.Discarding(),
            authorizationService: authorization,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(db, scope, accessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: NullLogger<DeviceService>.Instance,
            sessionLoss: new SessionLossReader(presence, deployments, NullLogger<SessionLossReader>.Instance),
            liveStates: new FakeLiveDeviceStates(),
            pluginConfig: PluginViews.Over(db));
    }

    private async Task SeedViewerAsync()
    {
        var roleId = Guid.NewGuid();
        var permissionId = Guid.NewGuid();
        db.Users.Add(new User(userId, $"user-{userId:N}", "Viewer", null, UserStatus.Active, false));
        db.Roles.Add(new Role(roleId, $"role-{roleId:N}", "viewer", false));
        db.Permissions.Add(new Permission(permissionId, PermissionCodes.DevicesView, PermissionCodes.DevicesView, "test", false));
        db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        db.UserRoles.Add(new UserRole(userId, roleId, Now));
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedLightAsync()
    {
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{deviceId:N}", "Light", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Lamp", roomId: null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, rawPayloadJson: null, Now, Now));
        await db.SaveChangesAsync();
        return deviceId;
    }

    private async Task HideAsync(Guid deviceId)
    {
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, Now));
        await db.SaveChangesAsync();
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);
        public void Dispose() { }
    }
}
