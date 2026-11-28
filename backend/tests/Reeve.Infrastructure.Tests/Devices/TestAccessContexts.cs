using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Devices;

internal static class TestAccessContexts
{
    public static DeviceAccessContextProvider Create(
        ReeveDbContext dbContext, IAuthorizationService authorizationService,
        TimeProvider? time = null, AuthorizationCacheOptions? options = null)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return Create(dbContext, new MemoryCache(new MemoryCacheOptions()), authorizationService, accessor,
            time ?? TimeProvider.System, options ?? new AuthorizationCacheOptions());
    }

    public static DeviceAccessContextProvider Create(
        ReeveDbContext dbContext, IMemoryCache cache, IAuthorizationService authorizationService,
        ICurrentUserAccessor currentUserAccessor)
        => Create(dbContext, cache, authorizationService, currentUserAccessor, TimeProvider.System, new AuthorizationCacheOptions());

    private static DeviceAccessContextProvider Create(
        ReeveDbContext dbContext, IMemoryCache cache, IAuthorizationService authorizationService,
        ICurrentUserAccessor currentUserAccessor, TimeProvider time, AuthorizationCacheOptions options)
        => new(new DbAccessView(dbContext), cache, Options.Create(options),
            new AuthorizationCacheClock(time), authorizationService, currentUserAccessor,
            HomeConfigs.Over(dbContext), NullLogger<DeviceAccessContextProvider>.Instance);

    private static long versionSeed;

    private sealed class DbAccessView(ReeveDbContext db) : IConfigView<AccessState>
    {
        private static long versionSeed;
        public AccessState? TryGet()
        {
            var permissionCodes = db.UserRoles.Local
                .Join(db.RolePermissions.Local, userRole => userRole.RoleId, rolePermission => rolePermission.RoleId,
                    (userRole, rolePermission) => (userRole.UserId, rolePermission.PermissionId))
                .Join(db.Permissions.Local, rolePermission => rolePermission.PermissionId, permission => permission.Id,
                    (rolePermission, permission) => (rolePermission.UserId, permission.Code))
                .ToArray();
            var rows = new AccessRows(db.Users.Local.Select(user => (user.Id, user.Status)).ToArray(), permissionCodes,
                db.DeviceAccessOverrides.Local.Select(row => (row.UserId, row.LogicalDeviceId, row.Mode)).ToArray(),
                db.DeviceAccessTimeWindows.Local.Select(row => (row.UserId, row.LogicalDeviceId, row.DayOfWeek, row.StartTime, row.EndTime)).ToArray(),
                db.UserPresenceDevices.Local.Select(row => (row.LogicalDeviceId, row.UserId)).ToArray());
            return AccessState.Build(rows, Interlocked.Increment(ref versionSeed));
        }
    }
}
