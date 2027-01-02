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

public sealed class DeviceServiceSessionLossLabelTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly IAdapterSessionPresence presence = Substitute.For<IAdapterSessionPresence>();
    private readonly SettableConfigView<DeploymentState> deployments = new(DeploymentStates.Of());
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid lostInstance = Guid.NewGuid();
    private readonly Guid healthyInstance = Guid.NewGuid();

    public DeviceServiceSessionLossLabelTests()
    {
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Guid>(1) == lostInstance ? AdapterSessionReading.Absent : AdapterSessionReading.Present);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task The_typed_list_labels_a_session_lost_device_stale_and_the_other_plugins_device_fresh()
    {
        await SeedViewerAsync();
        var lostDevice = await SeedOnlineLightAsync(lostInstance);
        var healthyDevice = await SeedOnlineLightAsync(healthyInstance);

        var devices = await CreateService().GetTypedDevicesAsync(userId);

        var lost = devices.Single(device => device.Id == lostDevice);
        lost.Availability.Should().Be(nameof(DeviceAvailability.Online));
        lost.Freshness.Should().Be("stale");
        devices.Single(device => device.Id == healthyDevice).Freshness.Should().Be("fresh");
    }

    [Fact]
    public async Task The_typed_detail_labels_a_session_lost_device_stale()
    {
        await SeedViewerAsync();
        var lostDevice = await SeedOnlineLightAsync(lostInstance);

        var detail = await CreateService().GetTypedDeviceAsync(userId, lostDevice);

        detail.Availability.Should().Be(nameof(DeviceAvailability.Online));
        detail.Freshness.Should().Be("stale");
    }

    [Fact]
    public async Task While_the_deployments_are_not_loaded_the_device_keeps_its_label()
    {
        await SeedViewerAsync();
        var lostDevice = await SeedOnlineLightAsync(lostInstance);
        deployments.Set(null);

        var devices = await CreateService().GetTypedDevicesAsync(userId);

        devices.Single(device => device.Id == lostDevice).Freshness.Should().Be("fresh");
    }

    [Theory]
    [InlineData("Sensor", 25, true)]
    [InlineData("Sensor", 1, false)]
    [InlineData("Light", 25, false)]
    public async Task The_typed_detail_says_silent_only_for_a_device_whose_quiet_means_its_value_is_not_current(
        string deviceType, int hoursSinceReport, bool silent)
    {
        await SeedViewerAsync();
        var deviceId = await SeedOnlineDeviceAsync(healthyInstance, deviceType, Now.AddHours(-hoursSinceReport));

        var detail = await CreateService().GetTypedDeviceAsync(userId, deviceId);

        detail.Silent.Should().Be(silent);
    }

    private DeviceService CreateService()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        return TestDeviceServices.Create(
            db,
            clock,
            accessor: accessor,
            sessionLoss: new SessionLossReader(presence, deployments, NullLogger<SessionLossReader>.Instance));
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

    private Task<Guid> SeedOnlineLightAsync(Guid pluginInstanceId) =>
        SeedOnlineDeviceAsync(pluginInstanceId, "Light", Now);

    private async Task<Guid> SeedOnlineDeviceAsync(Guid pluginInstanceId, string deviceType, DateTimeOffset reportedAt)
    {
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(pluginInstanceId, $"ext-{deviceId:N}", deviceType, "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, deviceType, "Lamp", roomId: null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, rawPayloadJson: null, reportedAt, reportedAt));
        await db.SaveChangesAsync();
        return deviceId;
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);
        public void Dispose() { }
    }
}
