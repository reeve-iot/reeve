using System.Collections.Concurrent;
using Reeve.Domain.Alerts;

namespace Reeve.Api.Hubs;

public sealed record AdminConnectionScope(IReadOnlySet<string>? Ceiling, Guid? TokenId, bool AllowsSubjectGroup)
{
    public static AdminConnectionScope Session { get; } = new(null, null, true);

    public IReadOnlySet<string> Clamp(IReadOnlySet<string> codes) =>
        Ceiling is null ? codes : codes.Where(Ceiling.Contains).ToHashSet(StringComparer.Ordinal);

    public bool MaySeeSubjectAlerts(IReadOnlyCollection<string> codes, IReadOnlySet<string> groupViewPermissions) =>
        AllowsSubjectGroup && (Ceiling is null ? codes.Any(groupViewPermissions.Contains) : groupViewPermissions.All(codes.Contains));
}

public sealed class AdminConnectionRegistry
{
    private sealed class Entry(Guid userId, IReadOnlySet<string> held, AdminConnectionScope scope, Func<string, Task> join, Func<string, Task> leave, DateTimeOffset checkedAt)
    {
        public Guid UserId { get; } = userId;
        public AdminConnectionScope Scope { get; } = scope;
        public Func<string, Task> Join { get; } = join;
        public Func<string, Task> Leave { get; } = leave;
        public IReadOnlySet<string> Held { get; set; } = held;
        public HashSet<string> Joined { get; } = GroupsFor(userId, held, scope).ToHashSet(StringComparer.Ordinal);
        public DateTimeOffset LastSuccessfulCheck { get; set; } = checkedAt;
        public bool Denied { get; set; }
    }
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public int Count => entries.Count;

    public static IReadOnlyList<string> GroupsFor(Guid userId, IReadOnlyCollection<string> codes, AdminConnectionScope? scope = null)
    {
        var groups = codes.Order(StringComparer.Ordinal).Select(AdminHubGroups.Permission).ToList();
        var effective = scope ?? AdminConnectionScope.Session;
        if (effective.MaySeeSubjectAlerts(codes, UserGroupViewPermissions)) groups.Add(AdminHubGroups.User(userId));
        if (effective.MaySeeSubjectAlerts(codes, SceneUserGroupViewPermissions)) groups.Add(AdminHubGroups.SceneUser(userId));
        return groups;
    }

    private static readonly IReadOnlySet<string> UserGroupViewPermissions = AlertAccess.SubjectViewPermissions(AlertSubjectType.Device, AlertSubjectType.Automation, AlertSubjectType.Workflow);
    private static readonly IReadOnlySet<string> SceneUserGroupViewPermissions = AlertAccess.SubjectViewPermissions(AlertSubjectType.Scene);

    public void Add(Guid userId, string connectionId, IReadOnlySet<string> held, Func<string, Task> join, Func<string, Task> leave, DateTimeOffset checkedAt,
        AdminConnectionScope? scope = null) =>
        entries[connectionId] = new Entry(userId, held, scope ?? AdminConnectionScope.Session, join, leave, checkedAt);

    public void Remove(string connectionId) => entries.TryRemove(connectionId, out _);

    public Task RecheckAsync(Func<Guid, CancellationToken, Task<IReadOnlySet<string>>> heldCodes, DateTimeOffset now,
        TimeSpan grace, CancellationToken cancellationToken, Action<Exception>? onCheckFailure = null, Func<Guid, CancellationToken, Task<bool>>? tokenIsLive = null) =>
        RecheckAsync(heldCodes, () => now, grace, TimeSpan.FromSeconds(30), TimeProvider.System, cancellationToken, onCheckFailure, tokenIsLive);

    public async Task RecheckAsync(Func<Guid, CancellationToken, Task<IReadOnlySet<string>>> heldCodes, Func<DateTimeOffset> utcNow,
        TimeSpan grace, TimeSpan checkTimeout, TimeProvider timeProvider, CancellationToken cancellationToken, Action<Exception>? onCheckFailure = null,
        Func<Guid, CancellationToken, Task<bool>>? tokenIsLive = null)
    {
        foreach (var pair in entries.ToArray())
        {
            if (pair.Value.Denied)
            {
                await RemoveDeniedAsync(pair.Key, pair.Value);
                continue;
            }
            IReadOnlySet<string> held = new HashSet<string>();
            var decided = true;
            try
            {
                held = await ReadHeldAsync(pair.Value, heldCodes, tokenIsLive, checkTimeout, timeProvider, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) { decided = false; onCheckFailure?.Invoke(exception); }
            await ApplyCheckAsync(pair.Key, pair.Value, decided, held, utcNow, grace, cancellationToken);
        }
    }

    private async Task ApplyCheckAsync(string connectionId, Entry checkedEntry, bool decided, IReadOnlySet<string> held,
        Func<DateTimeOffset> utcNow, TimeSpan grace, CancellationToken cancellationToken)
    {
        if (!entries.TryGetValue(connectionId, out var current) || current != checkedEntry) return;
        if (decided && held.Count == 0)
        {
            current.Denied = true;
            await RemoveDeniedAsync(connectionId, current);
            return;
        }
        if (decided)
        {
            current.Held = held;
            current.LastSuccessfulCheck = utcNow();
        }
        var target = decided || utcNow() - current.LastSuccessfulCheck < grace ? current.Held : new HashSet<string>();
        await SyncGroupsAsync(current, GroupsFor(current.UserId, target, current.Scope), cancellationToken);
    }

    private static async Task<IReadOnlySet<string>> ReadHeldAsync(Entry entry,
        Func<Guid, CancellationToken, Task<IReadOnlySet<string>>> heldCodes, Func<Guid, CancellationToken, Task<bool>>? tokenIsLive,
        TimeSpan checkTimeout, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(checkTimeout, timeProvider);
        using var checkCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var held = await heldCodes(entry.UserId, checkCancellation.Token)
            .WaitAsync(checkCancellation.Token);
        var tokenId = entry.Scope.TokenId;
        if (tokenId is not null && tokenIsLive is not null && !await tokenIsLive(tokenId.Value, checkCancellation.Token).WaitAsync(checkCancellation.Token))
            held = new HashSet<string>();
        return entry.Scope.Clamp(held);
    }

    private static async Task SyncGroupsAsync(Entry entry, IReadOnlyList<string> target, CancellationToken cancellationToken)
    {
        foreach (var group in entry.Joined.Where(group => !target.Contains(group)).ToArray())
        {
            try { await entry.Leave(group); entry.Joined.Remove(group); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }
        foreach (var group in target.Where(group => !entry.Joined.Contains(group)))
        {
            try { await entry.Join(group); entry.Joined.Add(group); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }
    }

    private async Task RemoveDeniedAsync(string connectionId, Entry entry)
    {
        foreach (var group in entry.Joined.ToArray())
        {
            try { await entry.Leave(group); entry.Joined.Remove(group); }
            catch { return; }
        }
        entries.TryRemove(new KeyValuePair<string, Entry>(connectionId, entry));
    }
}
