using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authorization.Reconciling;

internal static class AccessStateLoader
{
    internal static ConfigParts<ReeveDbContext, AccessRows> Parts { get; } = new(
        new AccessRows([], [], [], [], []),
        new([typeof(User)], ReadUsersAsync),
        new([typeof(UserRole), typeof(Role), typeof(RolePermission), typeof(Permission)], ReadRoleCodesAsync),
        new([typeof(DeviceAccessOverride)], ReadOverridesAsync),
        new([typeof(DeviceAccessTimeWindow)], ReadWindowsAsync),
        new([typeof(SceneAccessOverride)], ReadSceneOverridesAsync),
        new([typeof(SceneAccessTimeWindow)], ReadSceneWindowsAsync),
        new([typeof(UserPresenceDevice)], ReadPresenceDevicesAsync));

    internal static Task<AccessRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        Parts.ReadAsync(db, null, null, cancellationToken);

    private static async Task<AccessRows> ReadUsersAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().OrderBy(user => user.Id)
            .Select(user => new { user.Id, user.Status, user.DisplayName, user.UserName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with
        {
            Users = [.. users.Select(row => (row.Id, row.Status))],
            Names = [.. users.Select(row => (row.Id, string.IsNullOrWhiteSpace(row.DisplayName) ? row.UserName : row.DisplayName))],
        };
    }

    private static async Task<AccessRows> ReadRoleCodesAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var codes = await db.UserRoles.AsNoTracking()
            .SelectMany(userRole => userRole.Role.RolePermissions, (userRole, mapping) => new { userRole.UserId, mapping.Permission.Code })
            .OrderBy(row => row.UserId).ThenBy(row => row.Code)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { RoleCodes = [.. codes.Select(row => (row.UserId, row.Code))] };
    }

    private static async Task<AccessRows> ReadOverridesAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var overrides = await db.DeviceAccessOverrides.AsNoTracking().OrderBy(row => row.UserId).ThenBy(row => row.LogicalDeviceId)
            .Select(row => new { row.UserId, row.LogicalDeviceId, row.Mode })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { Overrides = [.. overrides.Select(row => (row.UserId, row.LogicalDeviceId, row.Mode))] };
    }

    private static async Task<AccessRows> ReadWindowsAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var windows = await db.DeviceAccessTimeWindows.AsNoTracking()
            .OrderBy(row => row.UserId).ThenBy(row => row.LogicalDeviceId).ThenBy(row => row.DayOfWeek)
            .ThenBy(row => row.StartTime).ThenBy(row => row.EndTime)
            .Select(row => new { row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { Windows = [.. windows.Select(row => (row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime))] };
    }

    private static async Task<AccessRows> ReadSceneOverridesAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var sceneOverrides = await db.SceneAccessOverrides.AsNoTracking().OrderBy(row => row.UserId).ThenBy(row => row.SceneId)
            .Select(row => new { row.UserId, row.SceneId, row.Mode })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { SceneOverrides = [.. sceneOverrides.Select(row => (row.UserId, row.SceneId, row.Mode))] };
    }

    private static async Task<AccessRows> ReadSceneWindowsAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var sceneWindows = await db.SceneAccessTimeWindows.AsNoTracking()
            .OrderBy(row => row.UserId).ThenBy(row => row.SceneId).ThenBy(row => row.DayOfWeek)
            .ThenBy(row => row.StartTime).ThenBy(row => row.EndTime)
            .Select(row => new { row.UserId, row.SceneId, row.DayOfWeek, row.StartTime, row.EndTime })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { SceneWindows = [.. sceneWindows.Select(row => (row.UserId, row.SceneId, row.DayOfWeek, row.StartTime, row.EndTime))] };
    }

    private static async Task<AccessRows> ReadPresenceDevicesAsync(ReeveDbContext db, AccessRows rows, CancellationToken cancellationToken)
    {
        var presenceDevices = await db.UserPresenceDevices.AsNoTracking().OrderBy(row => row.LogicalDeviceId)
            .Select(row => new { row.LogicalDeviceId, row.UserId, row.DeviceKind, row.ReporterLabel })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows with { PresenceDevices = [.. presenceDevices.Select(row => (row.LogicalDeviceId, row.UserId, row.DeviceKind, row.ReporterLabel))] };
    }
}
