using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

internal sealed class RuntimeRig : IDisposable
{
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(10);

    private readonly Signal changed = new();

    public RuntimeRig(DateTimeOffset? start = null, string? installationId = "install-1", InMemoryBabyMonitorLocalStore? store = null)
    {
        Store = store ?? new InMemoryBabyMonitorLocalStore();
        Clock = new WatchedClock(start ?? new DateTimeOffset(2026, 10, 8, 2, 0, 0, TimeSpan.Zero));
        Api = new ScriptedBabyMonitorApiClient(Clock);
        Api.Ended += changed.Raise;
        Notifier.Touched += changed.Raise;
        Runtime = new BabyMonitorRuntime(
            Api, Updates, Session, new FakeInstallationIdProvider(installationId), Store, Player, DeadMan, Wake, Notifier,
            Clock, MonitorTimings.Default);
    }

    public WatchedClock Clock { get; }

    public ScriptedBabyMonitorApiClient Api { get; }

    public FakeDeviceUpdatesClient Updates { get; } = new();

    public FakeSessionService Session { get; } = new();

    public InMemoryBabyMonitorLocalStore Store { get; }

    public FakeAlarmPlayer Player { get; } = new();

    public FakeDeadManSwitch DeadMan { get; } = new();

    public FakeWakeLock Wake { get; } = new();

    public FakeBabyMonitorNotifier Notifier { get; } = new();

    public BabyMonitorRuntime Runtime { get; }

    public IBabyMonitorActivity Activity => Runtime;

    public void OwnedBy(Guid user)
    {
        Store.Owner = user;
        Session.CurrentUser = TestData.DefaultUser with { Id = user };
    }

    public static BabyMonitorMyProfileResponse Profile(string name = "Nursery")
        => new(Guid.NewGuid(), name, Guid.NewGuid(), "Camera", true, false);

    public MonitorSessionView View(Guid profileId) => Runtime.Snapshot.Single(view => view.ProfileId == profileId);

    public BabyMonitorEpisodeResponse Episode(Guid id, int ringCount = 1, bool acknowledged = false)
        => new(id, Clock.GetUtcNow(), BabyMonitorTriggers.Sound, "crying", Clock.GetUtcNow(), ringCount, acknowledged, null, null);

    public BabyMonitorMessage Message(
        Guid profileId, string kind, Guid? episodeId = null, int? ringCount = null, string? reason = null, string? subject = null)
        => new(profileId, kind, Clock.GetUtcNow())
        {
            EpisodeId = episodeId, RingCount = ringCount, Reason = reason, SubjectDisplayName = subject,
            Trigger = BabyMonitorTriggers.Sound, SoundClass = "crying",
        };

    public async Task<IReadOnlyList<Guid>> StartAsync(params BabyMonitorMyProfileResponse[] profiles)
    {
        var refused = await Runtime.StartAsync(profiles, CancellationToken.None);
        await Runtime.WhenIdleAsync();
        return refused;
    }

    public async Task StartAmongAsync(IReadOnlyCollection<Guid> existing, params BabyMonitorMyProfileResponse[] profiles)
    {
        await Runtime.StartAsync(profiles, CancellationToken.None, existing);
        await Runtime.WhenIdleAsync();
    }

    public async Task PassAsync(TimeSpan span, TimeSpan? step = null)
    {
        var size = step ?? Step;
        while (span > TimeSpan.Zero)
        {
            var next = span < size ? span : size;
            Clock.Advance(next);
            span -= next;
            await Runtime.WhenIdleAsync();
        }
    }

    public async Task HubAsync(BabyMonitorMessage message)
    {
        Updates.RaiseBabyMonitor(message);
        await Runtime.WhenIdleAsync();
    }

    public Task UntilAsync(Func<bool> condition, string because) => changed.UntilAsync(condition, because);

    public Task WhenTimerAsync(TimeSpan due) => Clock.WhenOneShotAsync(due);

    public void Dispose() => Runtime.Dispose();
}
