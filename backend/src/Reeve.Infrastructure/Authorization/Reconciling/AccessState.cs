using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Application.Devices;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Authorization.Reconciling;

public sealed class AccessState
{
    private static readonly FrozenSet<string> EmptyCodes = Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenDictionary<Guid, DeviceAccessOverrideMode> EmptyOverrides = new Dictionary<Guid, DeviceAccessOverrideMode>().ToFrozenDictionary();
    private static readonly FrozenDictionary<Guid, IReadOnlyList<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)>> EmptyWindows =
        new Dictionary<Guid, IReadOnlyList<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)>>().ToFrozenDictionary();

    private readonly FrozenDictionary<Guid, AccessUser> users;
    private readonly FrozenDictionary<Guid, DeviceViewers> deviceViewers;
    private readonly DeviceViewers defaultViewers;
    private readonly FrozenDictionary<Guid, Guid> presenceOwners;

    private AccessState(long version, FrozenDictionary<Guid, AccessUser> users,
        DeviceViewers defaultViewers, FrozenDictionary<Guid, DeviceViewers> deviceViewers,
        FrozenDictionary<Guid, Guid> presenceOwners)
    {
        Version = version;
        this.users = users;
        this.defaultViewers = defaultViewers;
        this.deviceViewers = deviceViewers;
        this.presenceOwners = presenceOwners;
    }

    public long Version { get; }

    public DeviceViewers ViewersOf(Guid logicalDeviceId) =>
        deviceViewers.TryGetValue(logicalDeviceId, out var viewers) ? viewers : defaultViewers;

    public UserStatus? StatusOf(Guid userId) => users.TryGetValue(userId, out var user) ? user.Status : null;

    public IReadOnlyCollection<string> RoleCodesOf(Guid userId) =>
        users.TryGetValue(userId, out var user) ? user.RoleCodes : EmptyCodes;

    internal UserAccessContext ContextOf(Guid userId, IReadOnlyCollection<string> codes)
    {
        var canView = AuthorizationPolicyEvaluator.HasPermission(codes, PermissionCodes.DevicesView);
        var canControl = AuthorizationPolicyEvaluator.HasPermission(codes, PermissionCodes.DevicesControl);
        var user = users.GetValueOrDefault(userId);
        var overrides = user?.DeviceOverrides ?? EmptyOverrides;
        return new UserAccessContext(canView || canControl, canControl,
            AuthorizationPolicyEvaluator.SeesMembersPresence(codes) ? overrides : WithOtherMembersPresenceHidden(userId, overrides),
            user?.DeviceWindows ?? EmptyWindows, null);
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

    internal static AccessState Build(AccessRows rows, long version)
    {
        var codes = rows.RoleCodes
            .GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Code).ToFrozenSet(StringComparer.OrdinalIgnoreCase));
        var overrides = rows.Overrides
            .GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group.ToFrozenDictionary(row => row.DeviceId, row => row.Mode));
        var windows = rows.Windows
            .GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group
                .GroupBy(row => row.DeviceId)
                .ToFrozenDictionary(device => device.Key,
                    device => (IReadOnlyList<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)>)device
                        .Select(row => (row.Day, row.Start, row.End)).ToImmutableArray()));

        var userMap = rows.Users.ToFrozenDictionary(row => row.Id, row => new AccessUser(
            row.Id,
            row.Status,
            codes.GetValueOrDefault(row.Id) ?? EmptyCodes,
            overrides.GetValueOrDefault(row.Id) ?? EmptyOverrides,
            windows.GetValueOrDefault(row.Id) ?? EmptyWindows));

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

        return new AccessState(version, userMap, defaultViewers, deviceViewers.ToFrozenDictionary(), presenceOwners);
    }
}

internal sealed record AccessUser(Guid Id, UserStatus Status, FrozenSet<string> RoleCodes,
    FrozenDictionary<Guid, DeviceAccessOverrideMode> DeviceOverrides,
    FrozenDictionary<Guid, IReadOnlyList<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)>> DeviceWindows);

internal sealed record AccessRows(
    IReadOnlyList<(Guid Id, UserStatus Status)> Users,
    IReadOnlyList<(Guid UserId, string Code)> RoleCodes,
    IReadOnlyList<(Guid UserId, Guid DeviceId, DeviceAccessOverrideMode Mode)> Overrides,
    IReadOnlyList<(Guid UserId, Guid DeviceId, DayOfWeek Day, TimeOnly Start, TimeOnly End)> Windows,
    IReadOnlyList<(Guid DeviceId, Guid OwnerUserId)> PresenceDevices);
