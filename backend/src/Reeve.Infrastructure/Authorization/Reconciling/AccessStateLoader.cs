using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authorization.Reconciling;

internal static class AccessStateLoader
{
    internal static async Task<AccessRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().OrderBy(user => user.Id)
            .Select(user => new { user.Id, user.Status })
            .ToListAsync(cancellationToken);
        var codes = await db.UserRoles.AsNoTracking()
            .SelectMany(userRole => userRole.Role.RolePermissions, (userRole, mapping) => new { userRole.UserId, mapping.Permission.Code })
            .OrderBy(row => row.UserId).ThenBy(row => row.Code)
            .ToListAsync(cancellationToken);
        var roleNames = await db.UserRoles.AsNoTracking()
            .Select(userRole => new { userRole.UserId, userRole.Role.Name })
            .OrderBy(row => row.UserId).ThenBy(row => row.Name)
            .ToListAsync(cancellationToken);
        var overrides = await db.DeviceAccessOverrides.AsNoTracking().OrderBy(row => row.UserId).ThenBy(row => row.LogicalDeviceId)
            .Select(row => new { row.UserId, row.LogicalDeviceId, row.Mode })
            .ToListAsync(cancellationToken);
        var windows = await db.DeviceAccessTimeWindows.AsNoTracking()
            .OrderBy(row => row.UserId).ThenBy(row => row.LogicalDeviceId).ThenBy(row => row.DayOfWeek)
            .ThenBy(row => row.StartTime).ThenBy(row => row.EndTime)
            .Select(row => new { row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime })
            .ToListAsync(cancellationToken);
        var sceneOverrides = await db.SceneAccessOverrides.AsNoTracking().OrderBy(row => row.UserId).ThenBy(row => row.SceneId)
            .Select(row => new { row.UserId, row.SceneId, row.Mode })
            .ToListAsync(cancellationToken);
        var sceneWindows = await db.SceneAccessTimeWindows.AsNoTracking()
            .OrderBy(row => row.UserId).ThenBy(row => row.SceneId).ThenBy(row => row.DayOfWeek)
            .ThenBy(row => row.StartTime).ThenBy(row => row.EndTime)
            .Select(row => new { row.UserId, row.SceneId, row.DayOfWeek, row.StartTime, row.EndTime })
            .ToListAsync(cancellationToken);
        var liveTokens = await db.PersonalAccessTokens.AsNoTracking()
            .Where(token => token.RevokedAtUtc == null)
            .OrderBy(token => token.Id)
            .Select(token => new { token.Id, token.ExpiresAtUtc })
            .ToListAsync(cancellationToken);

        var presenceDevices = await db.UserPresenceDevices.AsNoTracking().OrderBy(row => row.LogicalDeviceId)
            .Select(row => new { row.LogicalDeviceId, row.UserId })
            .ToListAsync(cancellationToken);

        return new AccessRows(
            [.. users.Select(row => (row.Id, row.Status))],
            [.. codes.Select(row => (row.UserId, row.Code))],
            [.. overrides.Select(row => (row.UserId, row.LogicalDeviceId, row.Mode))],
            [.. windows.Select(row => (row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime))],
            [.. presenceDevices.Select(row => (row.LogicalDeviceId, row.UserId))])
        {
            RoleNames = [.. roleNames.Select(row => (row.UserId, row.Name))],
            SceneOverrides = [.. sceneOverrides.Select(row => (row.UserId, row.SceneId, row.Mode))],
            SceneWindows = [.. sceneWindows.Select(row => (row.UserId, row.SceneId, row.DayOfWeek, row.StartTime, row.EndTime))],
            LiveTokens = [.. liveTokens.Select(row => (row.Id, row.ExpiresAtUtc))],
        };
    }
}
