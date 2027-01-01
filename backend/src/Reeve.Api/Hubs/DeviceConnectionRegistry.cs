using System.Collections.Concurrent;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;

namespace Reeve.Api.Hubs;

public sealed record DeviceConnectionScope(IReadOnlySet<string>? Ceiling, bool StandsInForOwner, bool IsToken)
{
    public static DeviceConnectionScope Session { get; } = new(null, true, false);

    public IReadOnlySet<string> Clamp(IReadOnlySet<string> codes) =>
        Ceiling is null ? codes : codes.Where(Ceiling.Contains).ToHashSet(StringComparer.Ordinal);
}

public static class InboxHubGroups
{
    public static string ForUser(Guid userId) => $"inbox:{userId}";
}

public sealed class DeviceConnectionRegistry(ILogger<DeviceConnectionRegistry>? logger = null)
{
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public int Count => entries.Count;

    public IReadOnlyList<string> Listening() => entries.Where(entry => !entry.Value.Muted).Select(entry => entry.Key).ToList();

    public static IReadOnlyList<string> GroupsFor(Guid userId, IReadOnlySet<string> codes, DeviceConnectionScope scope, bool muted)
    {
        var groups = new List<string>();
        if (scope.StandsInForOwner)
        {
            groups.Add(InboxHubGroups.ForUser(userId));
            if (!scope.IsToken) groups.Add(BabyMonitorHubGroups.ForUser(userId));
        }

        if (muted) return groups;
        if (scope.StandsInForOwner) groups.Add(DeviceViewers.GroupName(userId));
        groups.AddRange(ChangeGroups.For(userId, codes, scope));
        groups.AddRange(HelperHubGroups.For(userId, codes, scope));
        return groups;
    }

    public Task AddAsync(
        string connectionId, Guid userId, IReadOnlySet<string> held, DeviceConnectionScope scope,
        Func<string, Task> join, Func<string, Task> leave)
    {
        var entry = new Entry(userId, scope, join, leave) { Held = held };
        entries[connectionId] = entry;
        return SyncAsync(entry);
    }

    public void Remove(string connectionId) => entries.TryRemove(connectionId, out _);

    public Task SetMutedAsync(string connectionId, bool muted)
    {
        if (!entries.TryGetValue(connectionId, out var entry)) return Task.CompletedTask;
        entry.Muted = muted;
        return SyncAsync(entry);
    }

    public async Task RecheckAsync(Func<Guid, IReadOnlySet<string>?> heldCodes)
    {
        foreach (var (connectionId, entry) in entries)
        {
            if (heldCodes(entry.UserId) is not { } held) continue;
            entry.Held = entry.Scope.Clamp(held);
            try
            {
                await SyncAsync(entry);
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "The device hub groups of connection {ConnectionId} could not be changed; the next check tries again.", connectionId);
            }
        }
    }

    private static async Task SyncAsync(Entry entry)
    {
        await entry.Gate.WaitAsync();
        try
        {
            var target = GroupsFor(entry.UserId, entry.Held, entry.Scope, entry.Muted);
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
        finally
        {
            entry.Gate.Release();
        }
    }

    private sealed class Entry(Guid userId, DeviceConnectionScope scope, Func<string, Task> join, Func<string, Task> leave)
    {
        private volatile bool muted;
        private volatile IReadOnlySet<string> held = new HashSet<string>();

        public Guid UserId { get; } = userId;
        public DeviceConnectionScope Scope { get; } = scope;
        public Func<string, Task> Join { get; } = join;
        public Func<string, Task> Leave { get; } = leave;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public HashSet<string> Joined { get; } = new(StringComparer.Ordinal);

        public bool Muted
        {
            get => muted;
            set => muted = value;
        }

        public IReadOnlySet<string> Held
        {
            get => held;
            set => held = value;
        }
    }
}
