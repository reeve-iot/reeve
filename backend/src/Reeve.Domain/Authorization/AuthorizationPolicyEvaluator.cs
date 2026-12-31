using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Authorization;

public enum DeviceAccessResolutionSource
{
    RolePermissions = 0,
    HiddenOverride = 1,
    ViewOnlyOverride = 2,
    TimeWindowRestriction = 3
}

public sealed record EffectiveDeviceAccess(
    bool CanView,
    bool CanControl,
    DeviceAccessResolutionSource ResolutionSource,
    DeviceAccessOverrideMode? OverrideMode,
    bool IsTimeRestricted = false,
    bool IsWithinAllowedWindow = true);

public enum SceneAccessResolutionSource
{
    RolePermissions = 0,
    HiddenOverride = 1,
    TimeWindowRestriction = 2
}

public sealed record EffectiveSceneAccess(
    bool CanAccess,
    SceneAccessResolutionSource ResolutionSource,
    SceneAccessOverrideMode? OverrideMode,
    bool IsTimeRestricted = false,
    bool IsWithinAllowedWindow = true);

public static class AuthorizationPolicyEvaluator
{
    public static IReadOnlyCollection<string> ResolvePermissions(IEnumerable<Role> roles)
    {
        return roles
            .SelectMany(static role => role.RolePermissions)
            .Select(static mapping => mapping.Permission.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static code => code, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool HasPermission(IEnumerable<string> permissionCodes, string permissionCode)
    {
        return permissionCodes.Contains(permissionCode, StringComparer.OrdinalIgnoreCase);
    }

    public static EffectiveDeviceAccess ResolveDeviceAccess(
        IEnumerable<string> permissionCodes,
        DeviceAccessOverrideMode? overrideMode,
        bool isWithinAllowedWindow = true,
        bool isTimeRestricted = false,
        bool isAnotherMembersPresenceDevice = false)
    {
        if (!isWithinAllowedWindow)
        {
            return new EffectiveDeviceAccess(false, false, DeviceAccessResolutionSource.TimeWindowRestriction, overrideMode, IsTimeRestricted: true, IsWithinAllowedWindow: false);
        }

        if (overrideMode == DeviceAccessOverrideMode.Hidden)
        {
            return new EffectiveDeviceAccess(false, false, DeviceAccessResolutionSource.HiddenOverride, overrideMode, IsTimeRestricted: isTimeRestricted, IsWithinAllowedWindow: true);
        }

        if (overrideMode == DeviceAccessOverrideMode.ViewOnly)
        {
            return new EffectiveDeviceAccess(true, false, DeviceAccessResolutionSource.ViewOnlyOverride, overrideMode, IsTimeRestricted: isTimeRestricted, IsWithinAllowedWindow: true);
        }

        if (isAnotherMembersPresenceDevice && !SeesMembersPresence(permissionCodes))
        {
            return new EffectiveDeviceAccess(false, false, DeviceAccessResolutionSource.RolePermissions, overrideMode, IsTimeRestricted: isTimeRestricted, IsWithinAllowedWindow: true);
        }

        var baseCanControl = HasPermission(permissionCodes, PermissionCodes.DevicesControl);
        var baseCanView = baseCanControl || HasPermission(permissionCodes, PermissionCodes.DevicesView);

        return new EffectiveDeviceAccess(baseCanView, baseCanView && baseCanControl, DeviceAccessResolutionSource.RolePermissions, overrideMode, IsTimeRestricted: isTimeRestricted, IsWithinAllowedWindow: true);
    }

    public static bool SeesMembersPresence(IEnumerable<string> permissionCodes)
    {
        var codes = permissionCodes as ICollection<string> ?? permissionCodes.ToArray();
        return HasPermission(codes, PermissionCodes.LocationsView) || HasPermission(codes, PermissionCodes.HomeManage);
    }

    public static bool SeesCommandSenders(IEnumerable<string> permissionCodes)
    {
        var codes = permissionCodes as ICollection<string> ?? permissionCodes.ToArray();
        return HasPermission(codes, PermissionCodes.AuditView) || HasPermission(codes, PermissionCodes.UsersManage);
    }

    public static bool SeesHomeLocation(IEnumerable<string> permissionCodes) => SeesMembersPresence(permissionCodes);

    public static bool HasSceneVisibility(IEnumerable<string> permissionCodes)
    {
        var codes = permissionCodes as ICollection<string> ?? permissionCodes.ToArray();
        return HasPermission(codes, PermissionCodes.ScenesManage) ||
               HasPermission(codes, PermissionCodes.ScenesControl);
    }

    public static EffectiveSceneAccess ResolveSceneAccess(
        IEnumerable<string> permissionCodes,
        SceneAccessOverrideMode? overrideMode,
        bool isWithinAllowedWindow = true,
        bool isTimeRestricted = false)
    {
        if (!isWithinAllowedWindow)
        {
            return new EffectiveSceneAccess(false, SceneAccessResolutionSource.TimeWindowRestriction, overrideMode, IsTimeRestricted: true, IsWithinAllowedWindow: false);
        }

        if (overrideMode == SceneAccessOverrideMode.Hidden)
        {
            return new EffectiveSceneAccess(false, SceneAccessResolutionSource.HiddenOverride, overrideMode, IsTimeRestricted: isTimeRestricted, IsWithinAllowedWindow: true);
        }

        var canAccess = HasSceneVisibility(permissionCodes);
        return new EffectiveSceneAccess(canAccess, SceneAccessResolutionSource.RolePermissions, overrideMode, IsTimeRestricted: isTimeRestricted, IsWithinAllowedWindow: true);
    }

    public static bool IsWithinAllowedWindow(
        IEnumerable<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)> windows,
        DateTimeOffset utcNow,
        string? homeTimeZoneId)
        => IsWithinAllowedWindow(windows, AccessTimeWindows.HomeLocalMomentAt(utcNow, homeTimeZoneId));

    public static bool IsWithinAllowedWindow(
        IEnumerable<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)> windows,
        HomeLocalMoment? homeLocalNow)
    {
        var windowsList = windows.ToList();
        if (windowsList.Count == 0)
        {
            return true;
        }

        return homeLocalNow is not null
            && windowsList.Any(window => AccessTimeWindows.IsOpen(window.DayOfWeek, window.StartTime, window.EndTime, homeLocalNow));
    }
}
