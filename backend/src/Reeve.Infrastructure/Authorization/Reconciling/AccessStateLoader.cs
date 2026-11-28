using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authorization.Reconciling;

internal static class AccessStateLoader
{
    internal static async Task<AccessRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking()
            .Select(user => new { user.Id, user.Status })
            .ToListAsync(cancellationToken);
        var codes = await db.UserRoles.AsNoTracking()
            .SelectMany(userRole => userRole.Role.RolePermissions, (userRole, mapping) => new { userRole.UserId, mapping.Permission.Code })
            .ToListAsync(cancellationToken);
        var overrides = await db.DeviceAccessOverrides.AsNoTracking()
            .Select(row => new { row.UserId, row.LogicalDeviceId, row.Mode })
            .ToListAsync(cancellationToken);
        var windows = await db.DeviceAccessTimeWindows.AsNoTracking()
            .Select(row => new { row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime })
            .ToListAsync(cancellationToken);

        var presenceDevices = await db.UserPresenceDevices.AsNoTracking()
            .Select(row => new { row.LogicalDeviceId, row.UserId })
            .ToListAsync(cancellationToken);

        return new AccessRows(
            [.. users.Select(row => (row.Id, row.Status))],
            [.. codes.Select(row => (row.UserId, row.Code))],
            [.. overrides.Select(row => (row.UserId, row.LogicalDeviceId, row.Mode))],
            [.. windows.Select(row => (row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime))],
            [.. presenceDevices.Select(row => (row.LogicalDeviceId, row.UserId))]);
    }
}
