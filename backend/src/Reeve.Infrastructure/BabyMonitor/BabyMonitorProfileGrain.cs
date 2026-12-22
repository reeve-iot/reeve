using Orleans;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BabyMonitor;

internal sealed class BabyMonitorProfileGrain(
    BabyMonitorRooms rooms, [PersistentState("babyMonitor")] IPersistentState<BabyMonitorSavedRoom> saved)
    : Grain, IBabyMonitorProfileGrain
{
    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(1);

    private BabyMonitorRoom room = null!;
    private IGrainTimer? ticking;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        room = await rooms.OpenAsync(this.GetPrimaryKey(), saved.RecordExists ? saved.State : null, new Store(saved), cancellationToken);
        if (room.IsEvaluating)
        {
            KeepTicking();
        }
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken) =>
        room?.Delivered.WaitAsync(cancellationToken) ?? Task.CompletedTask;

    public Task<BabyMonitorSessionStart> StartSessionAsync(Guid userId, string installationId) => Answer(room.StartSession(userId, installationId));

    public Task<BabyMonitorRoomView?> HeartbeatAsync(Guid sessionId, Guid userId) => Answer(room.Heartbeat(sessionId, userId));

    public Task<BabyMonitorSessionEnd> EndSessionAsync(Guid sessionId, Guid userId) => Answer(room.EndSession(sessionId, userId));

    public Task<BabyMonitorSession[]> GetSessionsAsync() => Answer(room.LiveSessions());

    public Task<BabyMonitorRoomView> GetStateAsync() => Answer(room.State());

    public Task<bool> AcknowledgeAsync(Guid episodeId, Guid userId) => Answer(room.Acknowledge(episodeId, userId));

    public Task<BabyMonitorTestAlert> TestAlertAsync(Guid sessionId, Guid userId) => Answer(room.TestAlert(sessionId, userId));

    public Task OnSoundAsync(Guid cameraId, string soundClass, double? confidence)
    {
        room.Hear(cameraId, soundClass, confidence);
        KeepTicking();
        return Task.CompletedTask;
    }

    public Task OnListeningAsync(Guid cameraId, string? soundClass)
    {
        room.HearThatItListens(cameraId, soundClass);
        KeepTicking();
        return Task.CompletedTask;
    }

    public Task ProfileChangedAsync()
    {
        if (room.IsEvaluating)
        {
            room.ReadProfileAgain();
        }
        else
        {
            DeactivateOnIdle();
        }

        return Task.CompletedTask;
    }

    private Task<T> Answer<T>(T answer)
    {
        KeepTicking();
        return Task.FromResult(answer);
    }

    private void KeepTicking()
    {
        if (room.IsEvaluating)
        {
            ticking ??= this.RegisterGrainTimer(TickAsync, new GrainTimerCreationOptions(TickEvery, TickEvery) { KeepAlive = true });
        }
        else if (!room.HasProfile)
        {
            DeactivateOnIdle();
        }
    }

    private Task TickAsync(CancellationToken cancellationToken)
    {
        if (!room.Tick())
        {
            ticking?.Dispose();
            ticking = null;
            KeepTicking();
        }

        return Task.CompletedTask;
    }

    private sealed class Store(IPersistentState<BabyMonitorSavedRoom> saved) : IBabyMonitorRoomStore
    {
        private bool uncertain;

        public Task SaveAsync(BabyMonitorSavedRoom room) => WriteAsync(() =>
        {
            saved.State = room;
            return saved.WriteStateAsync();
        });

        public Task ClearAsync() => WriteAsync(saved.ClearStateAsync);

        private async Task WriteAsync(Func<Task> write)
        {
            if (uncertain)
            {
                await saved.ReadStateAsync();
            }

            uncertain = true;
            await write();
            uncertain = false;
        }
    }
}
