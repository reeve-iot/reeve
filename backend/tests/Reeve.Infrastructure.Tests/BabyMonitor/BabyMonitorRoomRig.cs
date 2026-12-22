using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

internal sealed class BabyMonitorRoomRig : IBabyMonitorMessageSender, IBabyMonitorRoomStore, IBabyMonitorProfileSource
{
    public static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly List<(Guid UserId, BabyMonitorMessage Message)> sent = [];

    public BabyMonitorRoomRig(int soundCount = 1, TimeSpan soundWindow = default, bool motion = false, params string[] sounds)
    {
        var rules = new BabyMonitorRules(
            Guid.NewGuid(), 1, Camera, new HashSet<string>(sounds.Length == 0 ? ["crying"] : sounds, StringComparer.OrdinalIgnoreCase),
            soundCount, soundWindow, 0.5, motion, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2), null);
        Profile = new BabyMonitorProfileSnapshot(
            rules.ProfileId, "Nursery", Camera, new Dictionary<Guid, string> { [Alex] = "Alex", [Sam] = "Sam" }, rules);
        Cameras.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new BabyMonitorCameraReading(true, false, Route));
        Pictures.ProbeAsync(Arg.Any<BabyMonitorCameraRoute>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorVerdict.Ok);
        Motion.ReadCountedAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(new HashSet<Guid>());
    }

    public Guid Camera { get; } = Guid.NewGuid();

    public Guid Alex { get; } = Guid.NewGuid();

    public Guid Sam { get; } = Guid.NewGuid();

    public BabyMonitorCameraRoute Route { get; } = new(Guid.NewGuid(), "cam-1");

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 22, 0, 0, TimeSpan.Zero));

    public BabyMonitorProfileSnapshot? Profile { get; set; }

    public BabyMonitorOptions Options { get; } = new() { Enabled = true };

    public IBabyMonitorCameraReader Cameras { get; } = Substitute.For<IBabyMonitorCameraReader>();

    public IBabyMonitorPictureProbe Pictures { get; } = Substitute.For<IBabyMonitorPictureProbe>();

    public ICameraMotionReader Motion { get; } = Substitute.For<ICameraMotionReader>();

    public BabyMonitorTestLogger<BabyMonitorRoom> Log { get; } = new();

    public BabyMonitorSavedRoom? Saved { get; private set; }

    public int Saves { get; private set; }

    public bool StorageFails { get; set; }

    public Func<Guid, CancellationToken, Task> Deliver { get; set; } = (_, _) => Task.CompletedTask;

    public (Guid UserId, BabyMonitorMessage Message)[] Sent
    {
        get
        {
            lock (sent)
            {
                return [.. sent];
            }
        }
    }

    public string[] KindsFor(Guid userId) => [.. Sent.Where(item => item.UserId == userId).Select(item => item.Message.Kind)];

    public async Task<BabyMonitorRoom> OpenAsync(BabyMonitorSavedRoom? saved = null)
    {
        var rooms = new BabyMonitorRooms(
            this, Cameras, Motion, Pictures, this, Microsoft.Extensions.Options.Options.Create(Options), Time, Time.GetUtcNow(), Log);
        var room = await rooms.OpenAsync(Profile?.Id ?? Guid.NewGuid(), saved, this, CancellationToken.None);
        await room.Settled;
        return room;
    }

    public async Task<bool> RunAsync(BabyMonitorRoom room, TimeSpan duration, Action? everySecond = null)
    {
        var goesOn = true;
        for (var passed = TimeSpan.Zero; passed < duration; passed += Second)
        {
            Time.Advance(Second);
            everySecond?.Invoke();
            goesOn = room.Tick();
            await room.Settled;
        }

        return goesOn;
    }

    public Task SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken)
    {
        lock (sent)
        {
            sent.Add((userId, message));
        }

        return Deliver(userId, cancellationToken);
    }

    public Task SaveAsync(BabyMonitorSavedRoom room) => Write(room);

    public Task ClearAsync() => Write(null);

    Task<BabyMonitorHousehold> IBabyMonitorProfileSource.LoadAsync(CancellationToken ct) => throw new NotSupportedException();

    Task<BabyMonitorProfileSnapshot?> IBabyMonitorProfileSource.LoadAsync(Guid profileId, CancellationToken ct) => Task.FromResult(Profile);

    private Task Write(BabyMonitorSavedRoom? room)
    {
        if (StorageFails)
        {
            return Task.FromException(new TimeoutException("storage"));
        }

        Saves++;
        Saved = room;
        return Task.CompletedTask;
    }
}
