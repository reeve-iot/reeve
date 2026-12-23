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
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Authentication;

public sealed partial class AuthorizationService(
    ReeveDbContext dbContext,
    IConfigView<AccessState> access,
    IFeatureConfig<HomeConfig> homeConfig,
    ISystemClock clock,
    ILogger<AuthorizationService>? logger = null,
    ICurrentUserAccessor? currentUserAccessor = null,
    IPatScopeFilter? patScopeFilter = null) : IAuthorizationService
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IConfigView<AccessState> access = access;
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

    public Task<IReadOnlyCollection<string>> GetPermissionCodesAsync(Guid userId, CancellationToken cancellationToken = default)
        => Task.FromResult(OwnTokenCodesOf(userId) ?? access.Current.RoleCodesOf(userId));

    private IReadOnlyCollection<string>? OwnTokenCodesOf(Guid userId)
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

        return null;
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

    public Task<EffectiveDeviceAccessResponse> GetEffectiveDeviceAccessAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        var state = access.Current;
        return Task.FromResult(ToResponse(deviceId, state.EffectiveDeviceAccess(userId, deviceId, CodesOf(state, userId), HomeNow())));
    }

    public Task<IReadOnlySet<DeviceViewer>> FilterViewersAsync(IReadOnlyCollection<DeviceViewer> viewers, CancellationToken cancellationToken = default)
    {
        if (viewers.Count == 0)
        {
            return Task.FromResult<IReadOnlySet<DeviceViewer>>(new HashSet<DeviceViewer>());
        }

        var state = access.Current;
        var homeNow = HomeNow();
        var codesByUser = viewers.Select(viewer => viewer.UserId).Distinct().ToDictionary(userId => userId, userId => CodesOf(state, userId));
        return Task.FromResult<IReadOnlySet<DeviceViewer>>(viewers
            .Where(viewer => state.EffectiveDeviceAccess(viewer.UserId, viewer.DeviceId, codesByUser[viewer.UserId], homeNow).CanView)
            .ToHashSet());
    }

    public Task<IReadOnlyDictionary<Guid, EffectiveDeviceAccessResponse>> GetPermanentDeviceAccessByUserAsync(
        IReadOnlyCollection<Guid> userIds, Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (userIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, EffectiveDeviceAccessResponse>>(new Dictionary<Guid, EffectiveDeviceAccessResponse>());
        }

        var state = access.Current;
        return Task.FromResult<IReadOnlyDictionary<Guid, EffectiveDeviceAccessResponse>>(userIds.Distinct().ToDictionary(
            userId => userId,
            userId => ToResponse(deviceId, state.PermanentDeviceAccess(userId, deviceId, state.RoleCodesOf(userId)))));
    }

    private IReadOnlyCollection<string> CodesOf(AccessState state, Guid userId) => OwnTokenCodesOf(userId) ?? state.RoleCodesOf(userId);

    private Lazy<HomeLocalMoment?> HomeNow() => new(() =>
        HouseholdTimeZone.LocalMomentAt(clock.UtcNow, (homeConfig.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Home))).TimeZoneId, logger));

    private static EffectiveDeviceAccessResponse ToResponse(Guid deviceId, EffectiveDeviceAccess resolved) => new(
        deviceId,
        resolved.CanView,
        resolved.CanControl,
        resolved.ResolutionSource.ToString(),
        resolved.OverrideMode?.ToString(),
        resolved.IsTimeRestricted,
        resolved.IsWithinAllowedWindow);

    public Task<Expression<Func<LogicalDevice, bool>>> GetAccessibleDevicesFilterAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = access.Current;
        return Task.FromResult(DeviceFilter(state.VisibleDevices(userId, CodesOf(state, userId), HomeNow())));
    }

    public Task<Expression<Func<LogicalDevice, bool>>> GetAccessibleDevicesFilterIgnoringTimeWindowsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = access.Current;
        return Task.FromResult(DeviceFilter(state.PermanentlyVisibleDevices(userId, CodesOf(state, userId))));
    }

    private static Expression<Func<LogicalDevice, bool>> DeviceFilter(AccessVisibility visibility)
    {
        var exceptions = visibility.Exceptions;
        return visibility.ByDefault ? device => !exceptions.Contains(device.Id) : device => exceptions.Contains(device.Id);
    }

    public Task<Expression<Func<Scene, bool>>> GetAccessibleScenesFilterAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = access.Current;
        var visibility = state.VisibleScenes(userId, CodesOf(state, userId), HomeNow());
        var exceptions = visibility.Exceptions;
        return Task.FromResult<Expression<Func<Scene, bool>>>(
            visibility.ByDefault ? scene => !exceptions.Contains(scene.Id) : scene => exceptions.Contains(scene.Id));
    }

    public Task<bool> CanAccessSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default)
    {
        var state = access.Current;
        return Task.FromResult(state.EffectiveSceneAccess(userId, sceneId, CodesOf(state, userId), HomeNow()).CanAccess);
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
