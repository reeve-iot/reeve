using System.Collections.Concurrent;
using Reeve.Domain.Alerts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Hubs;

public sealed record AdminConnectionScope(IReadOnlySet<string>? Ceiling, bool AllowsSubjectGroup)
{
    public static AdminConnectionScope Session { get; } = new(null, true);

    public IReadOnlySet<string> Clamp(IReadOnlySet<string> codes) =>
        Ceiling is null ? codes : codes.Where(Ceiling.Contains).ToHashSet(StringComparer.Ordinal);

    public bool MayReadAttachedHelpers(IReadOnlyCollection<string> codes) =>
        Ceiling is null || (AllowsSubjectGroup && codes.Any(PermissionCodes.DeviceReaders.Contains));

    public bool MaySeeSubjectAlerts(IReadOnlyCollection<string> codes, IReadOnlySet<string> groupViewPermissions) =>
        AllowsSubjectGroup && (Ceiling is null ? codes.Any(groupViewPermissions.Contains) : groupViewPermissions.All(codes.Contains));
}

public sealed class AdminConnectionRegistry(ILogger<AdminConnectionRegistry>? logger = null)
{
    private sealed class Entry(Guid userId, IReadOnlySet<string> held, AdminConnectionScope scope, Func<string, Task> join, Func<string, Task> leave)
    {
        public Guid UserId { get; } = userId;
        public AdminConnectionScope Scope { get; } = scope;
        public Func<string, Task> Join { get; } = join;
        public Func<string, Task> Leave { get; } = leave;
        public HashSet<string> Joined { get; } = GroupsFor(userId, held, scope).ToHashSet(StringComparer.Ordinal);
    }
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public int Count => entries.Count;

    public static IReadOnlyCollection<string> RealtimePermissionCodes { get; } =
        AlertAccess.RealtimePermissionCodes.Union(PermissionCodes.HelperReaders, StringComparer.Ordinal).ToArray();

    public static IReadOnlyCollection<string> RecheckedPermissionCodes { get; } =
        RealtimePermissionCodes.Union(PermissionCodes.DeviceReaders, StringComparer.Ordinal).ToArray();

    public static IReadOnlyList<string> GroupsFor(Guid userId, IReadOnlyCollection<string> codes, AdminConnectionScope? scope = null)
    {
        var groups = codes.Where(RealtimePermissionCodes.Contains).Order(StringComparer.Ordinal).Select(AdminHubGroups.Permission).ToList();
        var effective = scope ?? AdminConnectionScope.Session;
        if (codes.Any(PermissionCodes.IntegrationViewers.Contains)) groups.Add(AdminHubGroups.IntegrationViewers);
        if (codes.Any(PermissionCodes.HelperReaders.Contains))
        {
            groups.Add(AdminHubGroups.HelperReaders);
            if (effective.MayReadAttachedHelpers(codes)) groups.Add(AdminHubGroups.HelperReader(userId));
        }
        if (effective.MaySeeSubjectAlerts(codes, UserGroupViewPermissions)) groups.Add(AdminHubGroups.User(userId));
        if (effective.MaySeeSubjectAlerts(codes, SceneUserGroupViewPermissions)) groups.Add(AdminHubGroups.SceneUser(userId));
        return groups;
    }

    private static readonly IReadOnlySet<string> UserGroupViewPermissions = AlertAccess.SubjectViewPermissions(AlertSubjectType.Device, AlertSubjectType.Automation, AlertSubjectType.Workflow);
    private static readonly IReadOnlySet<string> SceneUserGroupViewPermissions = AlertAccess.SubjectViewPermissions(AlertSubjectType.Scene);

    public void Add(Guid userId, string connectionId, IReadOnlySet<string> held, Func<string, Task> join, Func<string, Task> leave,
        AdminConnectionScope? scope = null) =>
        entries[connectionId] = new Entry(userId, held, scope ?? AdminConnectionScope.Session, join, leave);

    public void Remove(string connectionId) => entries.TryRemove(connectionId, out _);

    public async Task RecheckAsync(Func<Guid, IReadOnlySet<string>?> heldCodes)
    {
        foreach (var (connectionId, entry) in entries)
        {
            if (heldCodes(entry.UserId) is not { } held) continue;
            try
            {
                await SyncGroupsAsync(entry, GroupsFor(entry.UserId, entry.Scope.Clamp(held), entry.Scope));
                if (entry.Joined.Count == 0) Remove(connectionId);
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "The admin groups of connection {ConnectionId} could not be changed; the next check tries again.", connectionId);
            }
        }
    }

    private static async Task SyncGroupsAsync(Entry entry, IReadOnlyList<string> target)
    {
        foreach (var group in entry.Joined.Except(target).ToArray())
        {
            await entry.Leave(group);
            entry.Joined.Remove(group);
        }
        foreach (var group in target.Except(entry.Joined).ToArray())
        {
            await entry.Join(group);
            entry.Joined.Add(group);
        }
    }
}
