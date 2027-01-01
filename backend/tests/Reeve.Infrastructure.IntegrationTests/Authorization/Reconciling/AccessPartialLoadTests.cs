using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Contracts;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Changes;

namespace Reeve.Infrastructure.IntegrationTests.Authorization.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class AccessPartialLoadTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly PartedGroupRig<AccessRows> rig = new(ConfigGroup.Access, AccessStateLoader.Parts);
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid otherUserId = Guid.NewGuid();
    private readonly Guid roleId = Guid.NewGuid();
    private readonly Guid permissionId = Guid.NewGuid();
    private readonly Guid sceneId = Guid.NewGuid();
    private LogicalDevice device = null!;

    public async ValueTask InitializeAsync()
    {
        var db = rig.Db;
        db.Users.Add(new User(userId, $"user-{userId:N}", "User", null, UserStatus.Active, false));
        db.Users.Add(new User(otherUserId, $"user-{otherUserId:N}", "Other", null, UserStatus.Active, false));
        db.Roles.Add(new Role(roleId, $"viewer-{roleId:N}", "viewer", false));
        db.Permissions.Add(new Permission(permissionId, $"test.{permissionId:N}", "test", "test", false));
        db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        db.UserRoles.Add(new UserRole(userId, roleId, Now));
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        device = new LogicalDevice(
            Guid.NewGuid(), "Light", "Lamp", null, new DeviceSource(pluginId, "lamp", "Light", null, Now), Now);
        db.LogicalDevices.Add(device);
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, device.Id, DeviceAccessOverrideMode.Hidden, Now));
        db.Scenes.Add(new Scene(sceneId, "Evening", null, null, null, true, userId, Now));
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public Task A_renamed_user_is_read() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        var user = await rig.Db.Users.SingleAsync(row => row.Id == userId);
        rig.Db.Entry(user).Property(row => row.DisplayName).CurrentValue = "Renamed";
        await rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_role_given_to_a_user_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.UserRoles.Add(new UserRole(otherUserId, roleId, Now));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_deleted_role_takes_its_codes() => rig.AssertPartialEqualsFullAsync(
        () => rig.Db.Roles.Where(role => role.Id == roleId).ExecuteDeleteAsync());

    [Fact]
    public Task A_new_device_override_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.DeviceAccessOverrides.Add(new DeviceAccessOverride(otherUserId, device.Id, DeviceAccessOverrideMode.Hidden, Now));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_device_window_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
            Guid.NewGuid(), userId, device.Id, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(9, 0)));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_scene_override_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.SceneAccessOverrides.Add(new SceneAccessOverride(userId, sceneId, SceneAccessOverrideMode.Hidden, Now));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_scene_window_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.SceneAccessTimeWindows.Add(new SceneAccessTimeWindow(
            Guid.NewGuid(), userId, sceneId, DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(22, 0)));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_presence_device_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.UserPresenceDevices.Add(new UserPresenceDevice(device.Id, userId, DeviceKind.Phone, null));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_deleted_device_takes_its_rules() => rig.AssertPartialEqualsFullAsync(
        () => rig.Db.LogicalDevices.Where(row => row.Id == device.Id).ExecuteDeleteAsync());

    [Fact]
    public Task Two_parts_saved_together_are_both_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.UserRoles.Add(new UserRole(otherUserId, roleId, Now));
        rig.Db.SceneAccessOverrides.Add(new SceneAccessOverride(userId, sceneId, SceneAccessOverrideMode.Hidden, Now));
        return rig.Db.SaveChangesAsync();
    });
}
