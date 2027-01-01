using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts;

namespace Reeve.Api.Realtime;

public sealed partial class SignalRHelperRealtimeNotifier(
    IHubContext<AdminUpdatesHub> adminHub,
    IHubContext<DeviceUpdatesHub> deviceHub,
    IDeviceViewerSnapshotProvider viewers,
    TimeProvider time,
    ILogger<SignalRHelperRealtimeNotifier> logger) : IHelperRealtimeNotifier, IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Slot> slots = [];
    private bool disposed;

    internal int HeldHelpers
    {
        get
        {
            lock (gate)
            {
                return slots.Count;
            }
        }
    }

    internal Task SendingOf(Guid helperId)
    {
        lock (gate)
        {
            return slots.TryGetValue(helperId, out var slot) ? slot.Sending : Task.CompletedTask;
        }
    }

    public void ValueChanged(Guid? attachedDeviceId, HelperValueChangedEvent change)
    {
        var message = new Message(attachedDeviceId, change);
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (slots.TryGetValue(change.Id, out var slot))
            {
                if (slot.Pending is not { } pending || pending.Change.Version < change.Version)
                {
                    slot.Pending = message;
                }

                return;
            }

            slot = new Slot();
            slots.Add(change.Id, slot);
            slot.Timer = time.CreateTimer(_ => WindowEnded(change.Id), null, Window, Timeout.InfiniteTimeSpan);
            Start(slot, message);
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

    private void WindowEnded(Guid helperId)
    {
        lock (gate)
        {
            if (!slots.TryGetValue(helperId, out var slot))
            {
                return;
            }

            if (!slot.Sending.IsCompleted)
            {
                slot.Timer?.Change(Window, Timeout.InfiniteTimeSpan);
            }
            else if (slot.Pending is { } pending)
            {
                slot.Pending = null;
                slot.Timer?.Change(Window, Timeout.InfiniteTimeSpan);
                Start(slot, pending);
            }
            else
            {
                slot.Timer?.Dispose();
                slots.Remove(helperId);
            }
        }
    }

    private void Start(Slot slot, Message message) => slot.Sending = Task.Run(() => SendAsync(message));

    private async Task SendAsync(Message message)
    {
        try
        {
            var groups = Audience(message.AttachedDeviceId);
            await Task.WhenAll(
                    adminHub.Clients.Groups(groups).SendAsync(AdminUpdatesHub.HelperValueChangedMethod, message.Change),
                    deviceHub.Clients.Groups(groups).SendAsync(AdminUpdatesHub.HelperValueChangedMethod, message.Change))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogNotSent(logger, exception, message.Change.Id);
        }
    }

    private IReadOnlyList<string> Audience(Guid? attachedDeviceId)
    {
        if (attachedDeviceId is not { } deviceId)
        {
            return [HelperHubGroups.Readers];
        }

        var allowed = viewers.TryGetViewers(deviceId)?.UserIds ?? [];
        return [HelperHubGroups.Managers, .. allowed.Select(HelperHubGroups.Reader)];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to push HelperValueChanged for helper {HelperId}; the next read reconciles.")]
    private static partial void LogNotSent(ILogger logger, Exception exception, Guid helperId);

    private sealed record Message(Guid? AttachedDeviceId, HelperValueChangedEvent Change);

    private sealed class Slot
    {
        public ITimer? Timer { get; set; }

        public Task Sending { get; set; } = Task.CompletedTask;

        public Message? Pending { get; set; }
    }
}
