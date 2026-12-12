using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Authentication;

public sealed partial class AuthorizationService(
    ReeveDbContext dbContext,
    IFeatureConfig<HomeConfig> homeConfig,
    ISystemClock clock,
    ILogger<AuthorizationService>? logger = null,
    ICurrentUserAccessor? currentUserAccessor = null,
    IPatScopeFilter? patScopeFilter = null) : IAuthorizationService
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IFeatureConfig<HomeConfig> homeConfig = homeConfig;
    private readonly ISystemClock clock = clock;
    private readonly ILogger<AuthorizationService> logger = logger ?? NullLogger<AuthorizationService>.Instance;
    private readonly ICurrentUserAccessor? currentUserAccessor = currentUserAccessor;
    private readonly IPatScopeFilter? patScopeFilter = patScopeFilter;

    public Task<bool> IsDeviceWithinPatScopeAsync(ClaimsPrincipal principal, Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (patScopeFilter is null)
        {
            return Task.FromResult(true);
        }
        return patScopeFilter.AllowsDeviceAsync(principal, deviceId, cancellationToken);
    }

    public Task<IReadOnlySet<Guid>> FilterDevicesWithinPatScopeAsync(ClaimsPrincipal principal, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default)
    {
        if (patScopeFilter is null)
        {
            return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>(deviceIds));
        }
        return patScopeFilter.FilterAllowedDevicesAsync(principal, deviceIds, cancellationToken);
    }

    public async Task<IReadOnlyCollection<string>> GetPermissionCodesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var principal = currentUserAccessor?.Principal;
        if (principal is not null && IsPrincipalPatAuthenticated(principal))
        {
            var principalUserId = ResolvePrincipalUserId(principal)
                ?? throw new InvalidOperationException(
                    "A personal-access-token principal carries no user identity; the effective permission set cannot be resolved.");

            if (principalUserId == userId)
            {
                var claimPermissions = principal
                    .FindAll(AuthenticationConstants.PermissionsClaim)
                    .Select(c => c.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                LogPatScopeEnforced(logger, claimPermissions.Count, userId);

                return claimPermissions;
            }

            LogPatCrossUserQuery(logger, principalUserId, userId);
        }

        var byUser = await LoadRolePermissionCodesByUserAsync([userId], cancellationToken);
        return byUser.TryGetValue(userId, out var codes) ? codes : [];
    }

    private async Task<Dictionary<Guid, List<string>>> LoadRolePermissionCodesByUserAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        var rows = await dbContext.UserRoles
            .Where(entity => userIds.Contains(entity.UserId))
            .SelectMany(entity => entity.Role.RolePermissions, (entity, mapping) => new { entity.UserId, mapping.Permission.Code })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private bool ActsThroughOwnToken(Guid actorUserId)
    {
        var principal = currentUserAccessor?.Principal;
        return principal is not null
            && IsPrincipalPatAuthenticated(principal)
            && ResolvePrincipalUserId(principal) == actorUserId;
    }

    private static bool IsPrincipalPatAuthenticated(ClaimsPrincipal principal)
        => principal.HasClaim(c => c.Type == PatScopeClaims.TokenIdClaim);

    private static Guid? ResolvePrincipalUserId(ClaimsPrincipal principal)
    {
        var value = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        return Guid.TryParse(value, out var userId) ? userId : null;
    }

    public async Task<EffectiveDeviceAccessResponse> GetEffectiveDeviceAccessAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        var viewer = new DeviceViewer(userId, deviceId);
        var permissions = await GetPermissionCodesAsync(userId, cancellationToken);
        var resolved = (await ResolveDeviceAccessAsync([viewer], new Dictionary<Guid, IReadOnlyCollection<string>> { [userId] = permissions },
            cancellationToken))[viewer];

        return new EffectiveDeviceAccessResponse(
            deviceId,
            resolved.CanView,
            resolved.CanControl,
            resolved.ResolutionSource.ToString(),
            resolved.OverrideMode?.ToString(),
            resolved.IsTimeRestricted,
            resolved.IsWithinAllowedWindow);
    }

    public async Task<IReadOnlySet<DeviceViewer>> FilterViewersAsync(IReadOnlyCollection<DeviceViewer> viewers, CancellationToken cancellationToken = default)
    {
        if (viewers.Count == 0)
        {
            return new HashSet<DeviceViewer>();
        }

        var userIds = viewers.Select(viewer => viewer.UserId).Distinct().ToArray();
        var permissionsByUser = new Dictionary<Guid, IReadOnlyCollection<string>>();
        var principal = currentUserAccessor?.Principal;
        if (principal is not null && IsPrincipalPatAuthenticated(principal))
        {
            foreach (var userId in userIds)
            {
                permissionsByUser[userId] = await GetPermissionCodesAsync(userId, cancellationToken);
            }
        }
        else
        {
            var byUser = await LoadRolePermissionCodesByUserAsync(userIds, cancellationToken);
            foreach (var userId in userIds)
            {
                permissionsByUser[userId] = byUser.TryGetValue(userId, out var codes) ? codes : [];
            }
        }

        var resolved = await ResolveDeviceAccessAsync(viewers, permissionsByUser, cancellationToken);
        return resolved.Where(entry => entry.Value.CanView).Select(entry => entry.Key).ToHashSet();
    }

    private async Task<Dictionary<DeviceViewer, EffectiveDeviceAccess>> ResolveDeviceAccessAsync(
        IReadOnlyCollection<DeviceViewer> viewers,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<string>> permissionsByUser,
        CancellationToken cancellationToken)
    {
        var userIds = viewers.Select(viewer => viewer.UserId).Distinct().ToArray();
        var deviceIds = viewers.Select(viewer => viewer.DeviceId).Distinct().ToArray();

        var overrides = (await dbContext.DeviceAccessOverrides
            .Where(entity => userIds.Contains(entity.UserId) && deviceIds.Contains(entity.LogicalDeviceId))
            .Select(entity => new { entity.UserId, entity.LogicalDeviceId, entity.Mode })
            .ToListAsync(cancellationToken))
            .ToDictionary(entity => new DeviceViewer(entity.UserId, entity.LogicalDeviceId), entity => (DeviceAccessOverrideMode?)entity.Mode);

        var windows = (await dbContext.DeviceAccessTimeWindows
            .Where(entity => userIds.Contains(entity.UserId) && deviceIds.Contains(entity.LogicalDeviceId))
            .Select(w => new { w.UserId, w.LogicalDeviceId, w.DayOfWeek, w.StartTime, w.EndTime })
            .ToListAsync(cancellationToken))
            .ToLookup(w => new DeviceViewer(w.UserId, w.LogicalDeviceId), w => (w.DayOfWeek, w.StartTime, w.EndTime));

        var presenceOwners = (await dbContext.UserPresenceDevices.AsNoTracking()
            .Where(entity => deviceIds.Contains(entity.LogicalDeviceId))
            .Select(entity => new { entity.LogicalDeviceId, entity.UserId })
            .ToListAsync(cancellationToken))
            .ToLookup(entity => entity.LogicalDeviceId, entity => entity.UserId);

        var homeLocalNow = windows.Count > 0 ? LoadHomeLocalMoment() : null;
        var resolved = new Dictionary<DeviceViewer, EffectiveDeviceAccess>(viewers.Count);
        foreach (var viewer in viewers.Distinct())
        {
            var viewerWindows = windows[viewer].ToList();
            var isTimeRestricted = viewerWindows.Count > 0;
            resolved[viewer] = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
                permissionsByUser[viewer.UserId],
                overrides.GetValueOrDefault(viewer),
                AuthorizationPolicyEvaluator.IsWithinAllowedWindow(viewerWindows, homeLocalNow),
                isTimeRestricted,
                presenceOwners[viewer.DeviceId].Any(owner => owner != viewer.UserId));
        }

        return resolved;
    }

    public async Task<IReadOnlyDictionary<Guid, EffectiveDeviceAccessResponse>> GetPermanentDeviceAccessByUserAsync(
        IReadOnlyCollection<Guid> userIds, Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (userIds.Count == 0)
        {
            return new Dictionary<Guid, EffectiveDeviceAccessResponse>();
        }

        var permissionsByUser = await LoadRolePermissionCodesByUserAsync(userIds, cancellationToken);
        var overridesByUser = await dbContext.DeviceAccessOverrides.AsNoTracking()
            .Where(entity => entity.LogicalDeviceId == deviceId && userIds.Contains(entity.UserId))
            .ToDictionaryAsync(entity => entity.UserId, entity => (DeviceAccessOverrideMode?)entity.Mode, cancellationToken);
        var timeRestrictedUsers = (await dbContext.DeviceAccessTimeWindows.AsNoTracking()
            .Where(entity => entity.LogicalDeviceId == deviceId && userIds.Contains(entity.UserId))
            .Select(entity => entity.UserId)
            .Distinct()
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var presenceOwner = await dbContext.UserPresenceDevices.AsNoTracking()
            .Where(entity => entity.LogicalDeviceId == deviceId)
            .Select(entity => (Guid?)entity.UserId)
            .SingleOrDefaultAsync(cancellationToken);

        var result = new Dictionary<Guid, EffectiveDeviceAccessResponse>(userIds.Count);
        foreach (var userId in userIds)
        {
            var permissions = permissionsByUser.TryGetValue(userId, out var codes) ? codes : (IReadOnlyCollection<string>)[];
            var overrideMode = overridesByUser.GetValueOrDefault(userId);
            var isTimeRestricted = timeRestrictedUsers.Contains(userId);
            var resolved = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
                permissions, overrideMode, isWithinAllowedWindow: true, isTimeRestricted: isTimeRestricted,
                isAnotherMembersPresenceDevice: presenceOwner is { } owner && owner != userId);
            result[userId] = new EffectiveDeviceAccessResponse(
                deviceId,
                resolved.CanView,
                resolved.CanControl,
                resolved.ResolutionSource.ToString(),
                resolved.OverrideMode?.ToString(),
                resolved.IsTimeRestricted,
                resolved.IsWithinAllowedWindow);
        }

        return result;
    }

    private HomeLocalMoment? LoadHomeLocalMoment() =>
        HouseholdTimeZone.LocalMomentAt(clock.UtcNow, (homeConfig.TryGet() ?? throw new ReplicaNotServingException()).TimeZoneId, logger);

    public Task<Expression<Func<LogicalDevice, bool>>> GetAccessibleDevicesFilterAsync(Guid userId, CancellationToken cancellationToken = default)
        => BuildAccessibleDevicesFilterAsync(userId, applyTimeWindows: true, cancellationToken);

    public Task<Expression<Func<LogicalDevice, bool>>> GetAccessibleDevicesFilterIgnoringTimeWindowsAsync(Guid userId, CancellationToken cancellationToken = default)
        => BuildAccessibleDevicesFilterAsync(userId, applyTimeWindows: false, cancellationToken);

    private async Task<Expression<Func<LogicalDevice, bool>>> BuildAccessibleDevicesFilterAsync(Guid userId, bool applyTimeWindows, CancellationToken cancellationToken)
    {
        var permissions = await GetPermissionCodesAsync(userId, cancellationToken);
        var hasBaseViewPermission = permissions.Contains(PermissionCodes.DevicesView, StringComparer.OrdinalIgnoreCase) ||
                                     permissions.Contains(PermissionCodes.DevicesControl, StringComparer.OrdinalIgnoreCase);
        var seesMembersPresence = AuthorizationPolicyEvaluator.SeesMembersPresence(permissions);

        if (!applyTimeWindows)
        {
            if (hasBaseViewPermission)
            {
                return BaseViewFilter(userId, seesMembersPresence);
            }

            return ViewOnlyOverrideFilter(userId);
        }

        var userHasWindows = await dbContext.DeviceAccessTimeWindows
            .AsNoTracking()
            .AnyAsync(w => w.UserId == userId, cancellationToken);
        var openWindows = AccessTimeWindows.OpenDeviceWindows(userHasWindows ? LoadHomeLocalMoment() : null);

        if (hasBaseViewPermission)
        {
            return TimeWindowedBaseViewFilter(userId, seesMembersPresence, openWindows);
        }
        else
        {
            return TimeWindowedViewOnlyFilter(userId, openWindows);
        }
    }

    private Expression<Func<LogicalDevice, bool>> BaseViewFilter(Guid userId, bool seesMembersPresence) =>
        d =>
            !dbContext.DeviceAccessOverrides.Any(o => o.UserId == userId && o.LogicalDeviceId == d.Id && o.Mode == DeviceAccessOverrideMode.Hidden) &&
            (seesMembersPresence ||
             !dbContext.UserPresenceDevices.Any(p => p.LogicalDeviceId == d.Id && p.UserId != userId) ||
             dbContext.DeviceAccessOverrides.Any(o => o.UserId == userId && o.LogicalDeviceId == d.Id));

    private Expression<Func<LogicalDevice, bool>> ViewOnlyOverrideFilter(Guid userId) =>
        d => dbContext.DeviceAccessOverrides.Any(o => o.UserId == userId && o.LogicalDeviceId == d.Id && o.Mode == DeviceAccessOverrideMode.ViewOnly);

    private Expression<Func<LogicalDevice, bool>> TimeWindowedBaseViewFilter(
        Guid userId, bool seesMembersPresence, Expression<Func<DeviceAccessTimeWindow, bool>> openWindows) =>
        d =>
            !dbContext.DeviceAccessOverrides.Any(o => o.UserId == userId && o.LogicalDeviceId == d.Id && o.Mode == DeviceAccessOverrideMode.Hidden) &&
            (seesMembersPresence ||
             !dbContext.UserPresenceDevices.Any(p => p.LogicalDeviceId == d.Id && p.UserId != userId) ||
             dbContext.DeviceAccessOverrides.Any(o => o.UserId == userId && o.LogicalDeviceId == d.Id)) &&
            (!dbContext.DeviceAccessTimeWindows.Any(w => w.UserId == userId && w.LogicalDeviceId == d.Id) ||
             dbContext.DeviceAccessTimeWindows.Where(openWindows).Any(w => w.UserId == userId && w.LogicalDeviceId == d.Id));

    private Expression<Func<LogicalDevice, bool>> TimeWindowedViewOnlyFilter(
        Guid userId, Expression<Func<DeviceAccessTimeWindow, bool>> openWindows) =>
        d =>
            dbContext.DeviceAccessOverrides.Any(o => o.UserId == userId && o.LogicalDeviceId == d.Id && o.Mode == DeviceAccessOverrideMode.ViewOnly) &&
            (!dbContext.DeviceAccessTimeWindows.Any(w => w.UserId == userId && w.LogicalDeviceId == d.Id) ||
             dbContext.DeviceAccessTimeWindows.Where(openWindows).Any(w => w.UserId == userId && w.LogicalDeviceId == d.Id));

    public async Task<Expression<Func<Scene, bool>>> GetAccessibleScenesFilterAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var permissions = await GetPermissionCodesAsync(userId, cancellationToken);
        if (!AuthorizationPolicyEvaluator.HasSceneVisibility(permissions))
        {
            return _ => false;
        }

        var userHasWindows = await dbContext.SceneAccessTimeWindows
            .AsNoTracking()
            .AnyAsync(w => w.UserId == userId, cancellationToken);
        var openWindows = AccessTimeWindows.OpenSceneWindows(userHasWindows ? LoadHomeLocalMoment() : null);

        return s =>
            !dbContext.SceneAccessOverrides.Any(o => o.UserId == userId && o.SceneId == s.Id && o.Mode == SceneAccessOverrideMode.Hidden) &&
            (!dbContext.SceneAccessTimeWindows.Any(w => w.UserId == userId && w.SceneId == s.Id) ||
             dbContext.SceneAccessTimeWindows.Where(openWindows).Any(w => w.UserId == userId && w.SceneId == s.Id));
    }

    public async Task<bool> CanAccessSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default)
    {
        var permissions = await GetPermissionCodesAsync(userId, cancellationToken);
        var overrideMode = await dbContext.SceneAccessOverrides
            .Where(entity => entity.UserId == userId && entity.SceneId == sceneId)
            .Select(entity => (SceneAccessOverrideMode?)entity.Mode)
            .SingleOrDefaultAsync(cancellationToken);

        var rawTimeWindows = await dbContext.SceneAccessTimeWindows
            .Where(entity => entity.UserId == userId && entity.SceneId == sceneId)
            .Select(w => new { w.DayOfWeek, w.StartTime, w.EndTime })
            .ToListAsync(cancellationToken);

        var windows = rawTimeWindows.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime)).ToList();
        var isTimeRestricted = windows.Count > 0;
        var homeLocalNow = isTimeRestricted ? LoadHomeLocalMoment() : null;
        var isWithinWindow = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, homeLocalNow);

        var resolved = AuthorizationPolicyEvaluator.ResolveSceneAccess(permissions, overrideMode, isWithinWindow, isTimeRestricted);
        return resolved.CanAccess;
    }

    public async Task EnsurePermissionAsync(Guid userId, string permissionCode, CancellationToken cancellationToken = default)
    {
        var permissionCodes = await GetPermissionCodesAsync(userId, cancellationToken);
        if (!permissionCodes.Contains(permissionCode, StringComparer.OrdinalIgnoreCase))
        {
            var principal = currentUserAccessor?.Principal;
            if (principal is not null && IsPrincipalPatAuthenticated(principal))
            {
                if (!PatCapabilityCeiling.Allowed.Contains(permissionCode))
                {
                    LogPatCeilingDenied(logger, userId, permissionCode);
                }
                else
                {
                    LogPatScopeDenied(logger, userId, permissionCode);
                }
            }
            else
            {
                logger.LogWarning(
                    "auth.permission_denied: user {UserId} denied permission '{Permission}'.",
                    userId,
                    permissionCode);
            }

            throw new PermissionDeniedException(permissionCode);
        }
    }

    public async Task<IReadOnlySet<string>?> GetGrantablePermissionCodesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        if (!ActsThroughOwnToken(actorUserId))
        {
            var actorIsSystemAdmin = await dbContext.UserRoles
                .AnyAsync(ur => ur.UserId == actorUserId && ur.Role.IsSystem, cancellationToken);
            if (actorIsSystemAdmin)
            {
                return null;
            }
        }

        var grantable = (await GetPermissionCodesAsync(actorUserId, cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var baselinePermissions = await dbContext.RolePermissions
            .Where(rp => rp.RoleId == SeedIds.HouseholdMemberRoleId)
            .Select(rp => rp.Permission.Code)
            .ToListAsync(cancellationToken);
        foreach (var code in baselinePermissions)
        {
            grantable.Add(code);
        }

        return grantable;
    }

    public async Task EnsureCanManageTargetUserAsync(Guid actorUserId, Guid targetUserId, CancellationToken cancellationToken = default)
    {
        if (actorUserId == targetUserId)
        {
            return;
        }

        var target = await dbContext.Users
            .Include(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
            .SingleOrDefaultAsync(u => u.Id == targetUserId, cancellationToken);
        if (target is null)
        {
            return;
        }

        var actorIsBuiltIn = !ActsThroughOwnToken(actorUserId) && await dbContext.Users
            .AnyAsync(u => u.Id == actorUserId && u.IsBuiltInAdministrator, cancellationToken);
        if (actorIsBuiltIn)
        {
            return;
        }

        var grantable = await GetGrantablePermissionCodesAsync(actorUserId, cancellationToken);
        if (grantable is null)
        {
            if (target.IsBuiltInAdministrator || target.UserRoles.Any(ur => ur.Role.IsSystem))
            {
                logger.LogWarning(
                    "auth.user_management_denied: administrator {ActorUserId} attempted to administer administrator {TargetUserId}.",
                    actorUserId, targetUserId);
                throw new UserManagementForbiddenException("You cannot manage another administrator account.");
            }

            return;
        }

        if (target.IsBuiltInAdministrator || target.UserRoles.Any(ur => ur.Role.IsSystem))
        {
            logger.LogWarning(
                "auth.user_management_denied: non-admin actor {ActorUserId} attempted to administer administrator {TargetUserId}.",
                actorUserId, targetUserId);
            throw new UserManagementForbiddenException("You cannot manage an administrator account.");
        }

        var targetCodes = await dbContext.UserRoles
            .Where(ur => ur.UserId == targetUserId)
            .SelectMany(ur => ur.Role.RolePermissions)
            .Select(rp => rp.Permission.Code)
            .Distinct()
            .ToListAsync(cancellationToken);

        var beyond = targetCodes
            .Where(code => !grantable.Contains(code))
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();
        if (beyond.Length > 0)
        {
            logger.LogWarning(
                "auth.user_management_denied: actor {ActorUserId} cannot administer higher-privileged user {TargetUserId} ({Count} permission(s) beyond its grantable set).",
                actorUserId, targetUserId, beyond.Length);
            throw new UserManagementForbiddenException(
                "You cannot manage a user who holds permissions you cannot grant.");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "auth.pat.ceiling_denied: PAT-authenticated user {UserId} denied permission '{Permission}' — not available to personal access tokens at all. Widening the token scope will not help; this call needs an interactive session.")]
    private static partial void LogPatCeilingDenied(ILogger logger, Guid userId, string permission);

    [LoggerMessage(Level = LogLevel.Information, Message = "auth.pat.scope_denied: PAT-authenticated user {UserId} denied permission '{Permission}' due to token scope restriction.")]
    private static partial void LogPatScopeDenied(ILogger logger, Guid userId, string permission);

    [LoggerMessage(Level = LogLevel.Debug, Message = "auth.pat.scope_enforced: effective permission set read from PAT principal claims ({Count} permissions) for user {UserId}.")]
    private static partial void LogPatScopeEnforced(ILogger logger, int count, Guid userId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "auth.pat.cross_user_query: token owned by {PrincipalUserId} asked for the permission set of {UserId}; answered from that user's own roles.")]
    private static partial void LogPatCrossUserQuery(ILogger logger, Guid principalUserId, Guid userId);
}
