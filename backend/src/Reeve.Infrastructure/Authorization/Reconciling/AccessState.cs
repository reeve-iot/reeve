using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Application.Devices;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using AccessWindow = (System.DayOfWeek DayOfWeek, System.TimeOnly StartTime, System.TimeOnly EndTime);

namespace Reeve.Infrastructure.Authorization.Reconciling;

public sealed class AccessState
{
    private static readonly AccessUser UnknownUser = new(
        Guid.Empty,
        UserStatus.Disabled,
        Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        new UserGrants([], []),
        FrozenDictionary<Guid, DeviceAccessOverrideMode>.Empty,
        FrozenDictionary<Guid, IReadOnlyList<AccessWindow>>.Empty,
        FrozenDictionary<Guid, SceneAccessOverrideMode>.Empty,
        FrozenDictionary<Guid, IReadOnlyList<AccessWindow>>.Empty);

    private readonly FrozenDictionary<Guid, AccessUser> users;
    private readonly FrozenDictionary<Guid, DeviceViewers> deviceViewers;
    private readonly DeviceViewers defaultViewers;
    private readonly FrozenDictionary<Guid, Guid> presenceOwners;
    private readonly FrozenDictionary<Guid, DateTimeOffset?> tokenExpiries;

    private AccessState(FrozenDictionary<Guid, AccessUser> users,
        DeviceViewers defaultViewers, FrozenDictionary<Guid, DeviceViewers> deviceViewers,
        FrozenDictionary<Guid, Guid> presenceOwners, FrozenDictionary<Guid, DateTimeOffset?> tokenExpiries)
    {
        this.users = users;
        this.defaultViewers = defaultViewers;
        this.deviceViewers = deviceViewers;
        this.presenceOwners = presenceOwners;
        this.tokenExpiries = tokenExpiries;
    }

    public DeviceViewers ViewersOf(Guid logicalDeviceId) =>
        deviceViewers.TryGetValue(logicalDeviceId, out var viewers) ? viewers : defaultViewers;

    public UserGrants? GrantsOf(Guid userId) => UserOf(userId) is { Status: UserStatus.Active } user ? user.Grants : null;

    public bool IsTokenLive(Guid tokenId, DateTimeOffset utcNow) =>
        tokenExpiries.TryGetValue(tokenId, out var expiresAtUtc) && (expiresAtUtc is null || expiresAtUtc > utcNow);

    internal bool Knows(Guid userId) => users.ContainsKey(userId);

    internal IReadOnlyCollection<string> RoleCodesOf(Guid userId) => UserOf(userId).RoleCodes;

    internal EffectiveDeviceAccess EffectiveDeviceAccess(
        Guid userId, Guid deviceId, IReadOnlyCollection<string> codes, Lazy<HomeLocalMoment?> homeNow) =>
        DeviceAccess(userId, deviceId, codes, windows => AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, homeNow.Value));

    internal EffectiveDeviceAccess PermanentDeviceAccess(Guid userId, Guid deviceId, IReadOnlyCollection<string> codes) =>
        DeviceAccess(userId, deviceId, codes, _ => true);

    internal AccessVisibility VisibleDevices(Guid userId, IReadOnlyCollection<string> codes, Lazy<HomeLocalMoment?> homeNow) =>
        VisibleDevices(userId, codes, deviceId => EffectiveDeviceAccess(userId, deviceId, codes, homeNow));

    internal AccessVisibility PermanentlyVisibleDevices(Guid userId, IReadOnlyCollection<string> codes) =>
        VisibleDevices(userId, codes, deviceId => PermanentDeviceAccess(userId, deviceId, codes));

    internal EffectiveSceneAccess EffectiveSceneAccess(
        Guid userId, Guid sceneId, IReadOnlyCollection<string> codes, Lazy<HomeLocalMoment?> homeNow)
    {
        var user = UserOf(userId);
        var isTimeRestricted = user.SceneWindows.TryGetValue(sceneId, out var windows);
        return AuthorizationPolicyEvaluator.ResolveSceneAccess(
            codes,
            user.SceneOverrides.TryGetValue(sceneId, out var mode) ? mode : null,
            !isTimeRestricted || AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows!, homeNow.Value),
            isTimeRestricted);
    }

    internal AccessVisibility VisibleScenes(Guid userId, IReadOnlyCollection<string> codes, Lazy<HomeLocalMoment?> homeNow)
    {
        var user = UserOf(userId);
        return AccessVisibility.Of(
            AuthorizationPolicyEvaluator.HasSceneVisibility(codes),
            user.SceneOverrides.Keys.Union(user.SceneWindows.Keys),
            sceneId => EffectiveSceneAccess(userId, sceneId, codes, homeNow).CanAccess);
    }

    internal UserAccessContext ContextOf(Guid userId, IReadOnlyCollection<string> codes)
    {
        var canView = AuthorizationPolicyEvaluator.HasPermission(codes, PermissionCodes.DevicesView);
        var canControl = AuthorizationPolicyEvaluator.HasPermission(codes, PermissionCodes.DevicesControl);
        var user = UserOf(userId);
        return new UserAccessContext(canView || canControl, canControl,
            AuthorizationPolicyEvaluator.SeesMembersPresence(codes)
                ? user.DeviceOverrides
                : WithOtherMembersPresenceHidden(userId, user.DeviceOverrides),
            user.DeviceWindows, null);
    }

    private AccessUser UserOf(Guid userId) => users.GetValueOrDefault(userId, UnknownUser);

    private EffectiveDeviceAccess DeviceAccess(
        Guid userId, Guid deviceId, IReadOnlyCollection<string> codes, Func<IReadOnlyList<AccessWindow>, bool> isOpen)
    {
        var user = UserOf(userId);
        var isTimeRestricted = user.DeviceWindows.TryGetValue(deviceId, out var windows);
        return AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            codes,
            user.DeviceOverrides.TryGetValue(deviceId, out var mode) ? mode : null,
            !isTimeRestricted || isOpen(windows!),
            isTimeRestricted,
            presenceOwners.TryGetValue(deviceId, out var ownerUserId) && ownerUserId != userId);
    }

    private AccessVisibility VisibleDevices(Guid userId, IReadOnlyCollection<string> codes, Func<Guid, EffectiveDeviceAccess> accessTo)
    {
        var user = UserOf(userId);
        return AccessVisibility.Of(
            AuthorizationPolicyEvaluator.HasPermission(codes, PermissionCodes.DevicesView)
                || AuthorizationPolicyEvaluator.HasPermission(codes, PermissionCodes.DevicesControl),
            user.DeviceOverrides.Keys.Union(user.DeviceWindows.Keys).Union(presenceOwners.Keys),
            deviceId => accessTo(deviceId).CanView);
    }

    private IReadOnlyDictionary<Guid, DeviceAccessOverrideMode> WithOtherMembersPresenceHidden(
        Guid userId, FrozenDictionary<Guid, DeviceAccessOverrideMode> overrides)
    {
        Dictionary<Guid, DeviceAccessOverrideMode>? merged = null;
        foreach (var (deviceId, ownerUserId) in presenceOwners)
        {
            if (ownerUserId == userId || overrides.ContainsKey(deviceId))
            {
                continue;
            }

            merged ??= new Dictionary<Guid, DeviceAccessOverrideMode>(overrides);
            merged[deviceId] = DeviceAccessOverrideMode.Hidden;
        }

        return merged ?? (IReadOnlyDictionary<Guid, DeviceAccessOverrideMode>)overrides;
    }

    internal static AccessState Build(AccessRows rows)
    {
        var codes = rows.RoleCodes
            .GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Code).ToFrozenSet(StringComparer.OrdinalIgnoreCase));
        var roleNames = rows.RoleNames.ToLookup(row => row.UserId, row => row.Name);
        var overrides = OverridesByUser(rows.Overrides);
        var windows = WindowsByUser(rows.Windows);
        var sceneOverrides = OverridesByUser(rows.SceneOverrides);
        var sceneWindows = WindowsByUser(rows.SceneWindows);

        var userMap = rows.Users.ToFrozenDictionary(row => row.Id, row =>
        {
            var roleCodes = codes.GetValueOrDefault(row.Id) ?? UnknownUser.RoleCodes;
            return new AccessUser(
                row.Id,
                row.Status,
                roleCodes,
                UserGrants.Of(roleNames[row.Id], roleCodes),
                overrides.GetValueOrDefault(row.Id) ?? UnknownUser.DeviceOverrides,
                windows.GetValueOrDefault(row.Id) ?? UnknownUser.DeviceWindows,
                sceneOverrides.GetValueOrDefault(row.Id) ?? UnknownUser.SceneOverrides,
                sceneWindows.GetValueOrDefault(row.Id) ?? UnknownUser.SceneWindows);
        });

        var defaultUserIds = userMap.Values
            .Where(user => user.Status == UserStatus.Active
                && (AuthorizationPolicyEvaluator.HasPermission(user.RoleCodes, PermissionCodes.DevicesView)
                    || AuthorizationPolicyEvaluator.HasPermission(user.RoleCodes, PermissionCodes.DevicesControl)))
            .Select(user => user.Id)
            .ToHashSet();
        var viewersBySet = new Dictionary<string, DeviceViewers>(StringComparer.Ordinal);
        DeviceViewers ViewersFor(HashSet<Guid> ids)
        {
            var sorted = ids.Order().ToArray();
            var key = string.Join(";", sorted.Select(id => id.ToString("N")));
            if (!viewersBySet.TryGetValue(key, out var viewers))
            {
                viewers = DeviceViewers.From(sorted);
                viewersBySet.Add(key, viewers);
            }

            return viewers;
        }

        var presenceOwners = rows.PresenceDevices.ToFrozenDictionary(row => row.DeviceId, row => row.OwnerUserId);
        HashSet<Guid> BaseViewersOf(Guid deviceId) =>
            presenceOwners.TryGetValue(deviceId, out var ownerUserId)
                ? defaultUserIds.Where(id => id == ownerUserId || AuthorizationPolicyEvaluator.SeesMembersPresence(userMap[id].RoleCodes)).ToHashSet()
                : new HashSet<Guid>(defaultUserIds);

        var defaultViewers = ViewersFor(defaultUserIds);
        var deviceViewers = new Dictionary<Guid, DeviceViewers>();
        var overridesByDevice = rows.Overrides.ToLookup(row => row.DeviceId);
        foreach (var deviceId in overridesByDevice.Select(group => group.Key).Union(presenceOwners.Keys))
        {
            var ids = BaseViewersOf(deviceId);
            foreach (var row in overridesByDevice[deviceId])
            {
                if (row.Mode == DeviceAccessOverrideMode.Hidden)
                {
                    ids.Remove(row.UserId);
                }
                else if (row.Mode == DeviceAccessOverrideMode.ViewOnly
                    && userMap.TryGetValue(row.UserId, out var user)
                    && user.Status == UserStatus.Active)
                {
                    ids.Add(row.UserId);
                }
            }

            deviceViewers.Add(deviceId, ViewersFor(ids));
        }

        return new AccessState(userMap, defaultViewers, deviceViewers.ToFrozenDictionary(), presenceOwners,
            rows.LiveTokens.ToFrozenDictionary(row => row.Id, row => row.ExpiresAtUtc));
    }

    private static Dictionary<Guid, FrozenDictionary<Guid, TMode>> OverridesByUser<TMode>(
        IReadOnlyList<(Guid UserId, Guid TargetId, TMode Mode)> rows) =>
        rows.GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group.ToFrozenDictionary(row => row.TargetId, row => row.Mode));

    private static Dictionary<Guid, FrozenDictionary<Guid, IReadOnlyList<AccessWindow>>> WindowsByUser(
        IReadOnlyList<(Guid UserId, Guid TargetId, DayOfWeek Day, TimeOnly Start, TimeOnly End)> rows) =>
        rows.GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group
                .GroupBy(row => row.TargetId)
                .ToFrozenDictionary(target => target.Key,
                    target => (IReadOnlyList<AccessWindow>)target.Select(row => (row.Day, row.Start, row.End)).ToImmutableArray()));
}

internal sealed record AccessVisibility(bool ByDefault, List<Guid> Exceptions)
{
    internal static AccessVisibility Of(bool byDefault, IEnumerable<Guid> candidates, Func<Guid, bool> isVisible) =>
        new(byDefault, candidates.Where(id => isVisible(id) != byDefault).ToList());
}

internal sealed record AccessUser(Guid Id, UserStatus Status, FrozenSet<string> RoleCodes, UserGrants Grants,
    FrozenDictionary<Guid, DeviceAccessOverrideMode> DeviceOverrides,
    FrozenDictionary<Guid, IReadOnlyList<AccessWindow>> DeviceWindows,
    FrozenDictionary<Guid, SceneAccessOverrideMode> SceneOverrides,
    FrozenDictionary<Guid, IReadOnlyList<AccessWindow>> SceneWindows);

internal sealed record AccessRows(
    IReadOnlyList<(Guid Id, UserStatus Status)> Users,
    IReadOnlyList<(Guid UserId, string Code)> RoleCodes,
    IReadOnlyList<(Guid UserId, Guid DeviceId, DeviceAccessOverrideMode Mode)> Overrides,
    IReadOnlyList<(Guid UserId, Guid DeviceId, DayOfWeek Day, TimeOnly Start, TimeOnly End)> Windows,
    IReadOnlyList<(Guid DeviceId, Guid OwnerUserId)> PresenceDevices)
{
    public IReadOnlyList<(Guid UserId, string Name)> RoleNames { get; init; } = [];

    public IReadOnlyList<(Guid UserId, Guid SceneId, SceneAccessOverrideMode Mode)> SceneOverrides { get; init; } = [];

    public IReadOnlyList<(Guid UserId, Guid SceneId, DayOfWeek Day, TimeOnly Start, TimeOnly End)> SceneWindows { get; init; } = [];

    public IReadOnlyList<(Guid Id, DateTimeOffset? ExpiresAtUtc)> LiveTokens { get; init; } = [];
}
