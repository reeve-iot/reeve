using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Contracts.Changes;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Changes;
using DeviceViewersAudience = Reeve.Api.Hubs.ChangeAudience.DeviceViewers;

namespace Reeve.Api.Realtime;

public sealed partial class SignalRClientChangeNotifier(
    IHubContext<DeviceUpdatesHub> hubContext,
    DeviceConnectionRegistry connections,
    HubPeers peers,
    IDeviceViewerSnapshotProvider viewers,
    TimeProvider time,
    ILogger<SignalRClientChangeNotifier> logger) : IClientChangeListener, IDisposable
{
    internal const int MostIds = 50;

    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    private readonly Lock gate = new();
    private readonly Dictionary<ChangeKind, Slot> slots = [];
    private bool disposed;

    public void Changed(IReadOnlyCollection<Change> changes)
    {
        if (connections.Count == 0 && peers.Listening(nameof(DeviceUpdatesHub)).Count == 0)
        {
            return;
        }

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            foreach (var kind in changes.GroupBy(change => change.Kind).Where(kind => ChangeAudience.Of(kind.Key) is not ChangeAudience.Nobody))
            {
                var open = slots.TryGetValue(kind.Key, out var slot);
                slot ??= new Slot();
                slot.Pending ??= new Pending();
                foreach (var change in kind)
                {
                    slot.Pending.Add(change);
                }

                if (open)
                {
                    continue;
                }

                slots.Add(kind.Key, slot);
                var ended = kind.Key;
                slot.Timer = time.CreateTimer(_ => WindowEnded(ended), null, Window, Timeout.InfiniteTimeSpan);
                Start(kind.Key, slot);
            }
        }
    }

    public Task MissedAsync(CancellationToken ct) =>
        connections.Listening() is { Count: > 0 } here
            ? hubContext.Clients.Clients(here).SendAsync(DeviceUpdatesHub.ChangesMissedMethod, ct)
            : Task.CompletedTask;

    internal Task SendingOf(ChangeKind kind)
    {
        lock (gate)
        {
            return slots.TryGetValue(kind, out var slot) ? slot.Sending : Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var slot in slots.Values)
            {
                slot.Timer?.Dispose();
            }

            slots.Clear();
        }
    }

    private void WindowEnded(ChangeKind kind)
    {
        lock (gate)
        {
            if (!slots.TryGetValue(kind, out var slot))
            {
                return;
            }

            if (slot.Sending.IsCompleted && slot.Pending is null)
            {
                slot.Timer?.Dispose();
                slots.Remove(kind);
                return;
            }

            slot.Timer?.Change(Window, Timeout.InfiniteTimeSpan);
            if (slot.Sending.IsCompleted)
            {
                Start(kind, slot);
            }
        }
    }

    private void Start(ChangeKind kind, Slot slot)
    {
        var ids = slot.Pending!.SortedIds();
        slot.Pending = null;
        slot.Sending = Task.Run(() => SendAsync(kind, ids));
    }

    private async Task SendAsync(ChangeKind kind, IReadOnlyList<Guid>? ids)
    {
        try
        {
            await Task.WhenAll(Sends(kind, ids)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogNotSent(logger, exception, kind);
        }
    }

    private IEnumerable<Task> Sends(ChangeKind kind, IReadOnlyList<Guid>? ids) =>
        ChangeAudience.Of(kind) switch
        {
            ChangeAudience.Everyone or ChangeAudience.Holders => [Send(ChangeGroups.Kind(kind), kind, ids)],
            ChangeAudience.EveryoneWithoutIds or ChangeAudience.SomeOfHolders or ChangeAudience.SignedInOrHolders => [Send(ChangeGroups.Kind(kind), kind, null)],
            DeviceViewersAudience => ToViewers(kind, ids),
            ChangeAudience.Owner owner => ToOwners(kind, ids, owner.OthersPermissions.Count > 0),
            _ => [],
        };

    private IEnumerable<Task> ToOwners(ChangeKind kind, IReadOnlyList<Guid>? ids, bool othersRead)
    {
        if (ids is null)
        {
            return [Send([ChangeGroups.Kind(kind), ChangeGroups.Own(kind)], kind, null)];
        }

        var owners = ids.Select(id => Send(ChangeGroups.OwnedBy(kind, id), kind, [id]));
        return othersRead ? owners.Prepend(Send(ChangeGroups.Kind(kind), kind, ids)) : owners;
    }

    private IEnumerable<Task> ToViewers(ChangeKind kind, IReadOnlyList<Guid>? ids)
    {
        var seen = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var id in ids ?? [])
        {
            if (viewers.TryGetViewers(id) is not { } allowed)
            {
                return [Send(ChangeGroups.Kind(kind), kind, null)];
            }

            foreach (var group in allowed.GroupNames)
            {
                if (!seen.TryGetValue(group, out var visible))
                {
                    visible = [];
                    seen.Add(group, visible);
                }

                visible.Add(id);
            }
        }

        return ids is null
            ? [Send(ChangeGroups.Kind(kind), kind, null)]
            : seen.GroupBy(pair => string.Join(';', pair.Value), pair => pair, StringComparer.Ordinal)
                .Select(same => Send(same.Select(pair => pair.Key).ToList(), kind, same.First().Value))
                .Append(Send(ChangeGroups.Own(kind), kind, null));
    }

    private Task Send(string group, ChangeKind kind, IReadOnlyList<Guid>? ids) => Send([group], kind, ids);

    private Task Send(IReadOnlyList<string> groups, ChangeKind kind, IReadOnlyList<Guid>? ids) =>
        hubContext.Clients.Groups(groups).SendAsync(DeviceUpdatesHub.ChangedMethod, new ChangedMessage(kind, ids));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to tell clients that {Kind} changed; they read it again after a reconnect.")]
    private static partial void LogNotSent(ILogger logger, Exception exception, ChangeKind kind);

    private sealed class Pending
    {
        private HashSet<Guid>? ids = [];

        public IReadOnlyList<Guid>? SortedIds() => ids?.Order().ToList();

        public void Add(Change change)
        {
            if (change is not { Id: { } id, Removed: false })
            {
                ids = null;
                return;
            }

            ids?.Add(id);
            if (ids?.Count > MostIds)
            {
                ids = null;
            }
        }
    }

    private sealed class Slot
    {
        public ITimer? Timer { get; set; }

        public Task Sending { get; set; } = Task.CompletedTask;

        public Pending? Pending { get; set; }
    }
}
