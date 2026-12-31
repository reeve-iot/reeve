using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class PluginAttributionReadTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly FakePluginConfigView plugins = new();
    private readonly Guid userId = Guid.NewGuid();

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_source_of_an_unknown_instance_has_no_plugin_name()
    {
        await SeedViewerAsync();
        var sourceId = await SeedSourceAsync();
        plugins.Publish();

        var detail = await CreateService().GetPhysicalDeviceAsync(userId, sourceId);

        detail.PluginTypeId.Should().BeNull();
        detail.PluginDisplayName.Should().BeNull();
    }

    [Fact]
    public async Task A_read_is_refused_while_the_plugin_configuration_is_not_loaded()
    {
        await SeedViewerAsync();
        var sourceId = await SeedSourceAsync();

        var read = () => CreateService().GetPhysicalDeviceAsync(userId, sourceId);

        await read.Should().ThrowAsync<ConfigurationNotLoadedException>();
    }

    private PhysicalDeviceService CreateService()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var authorization = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return new PhysicalDeviceService(
            db, clock, accessor, authorization, TestAccessContexts.Create(db, authorization, accessor),
            Substitute.For<IPluginInstanceManager>(),
            new SessionLossReader(Substitute.For<IAdapterSessionPresence>(), NullLogger<SessionLossReader>.Instance),
            new FakeLiveDeviceStates(), plugins);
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

    private async Task<Guid> SeedSourceAsync()
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", roomId: null, source, Now));
        await db.SaveChangesAsync();
        return source.Id;
    }
}
