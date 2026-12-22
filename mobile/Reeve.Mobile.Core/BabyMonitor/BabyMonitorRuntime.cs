using System.Collections.Concurrent;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.BabyMonitor;

public sealed class BabyMonitorRuntime : IBabyMonitorSessions, IBabyMonitorActivity, IBabyMonitorAutoStop, IDisposable
{
    public const int MaxRunning = 4;

    public static readonly TimeSpan DeadManLead = TimeSpan.FromSeconds(180);

    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StillOnEvery = TimeSpan.FromHours(12);
    private static readonly TimeSpan HubNudgeEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ApiBudget = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan NetworkTailBudget = TimeSpan.FromSeconds(6);

    public static readonly TimeSpan SessionResolveBudget = NetworkTailBudget / 2;

    private readonly IBabyMonitorApiClient api;
    private readonly IDeviceUpdatesClient updates;
    private readonly ISessionService sessionService;
    private readonly IBabyMonitorLocalStore store;
    private readonly IAlarmPlayer player;
    private readonly IDeadManSwitch deadMan;
    private readonly IWakeLock wakeLock;
    private readonly IBabyMonitorNotifier notifier;
    private readonly TimeProvider timeProvider;
    private volatile MonitorTimings timings;
    private readonly TimeSpan? lossRingAfter;
    private readonly long origin;
    private readonly DateTimeOffset localAtOrigin;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken lifetimeToken;
    private int disposed;
    private readonly Lazy<Task<string>> installationId;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim effectGate = new(1, 1);
    private readonly SemaphoreSlim ownerGate = new(1, 1);
    private readonly Dictionary<Guid, MonitorSession> sessions = [];
    private readonly List<Guid> order = [];
    private readonly ConcurrentDictionary<Guid, int> slots = new();
    private readonly Dictionary<Guid, BabyMonitorHeardEntry> heard = [];
    private readonly Lazy<Task> heardLoad;

    private readonly Dictionary<Guid, BabyMonitorAlarmContent> appliedAlarms = [];
    private BabyMonitorProblemContent? appliedProblem;

    private readonly object stateLock = new();
    private bool runActive;
    private ITimer? tick;
    private DateTimeOffset? autoStopAt;
    private TimeSpan? nextStillOnAt;
    private bool disabledNoticePosted;
    private TimeOnly? armedAutoStop;
    private long autoStopChanges;

    private readonly object pendingLock = new();
    private readonly List<Task> pending = [];
    private readonly List<Task> deletes = [];
    private readonly List<Task> ticks = [];
    private int tickQueued;
    private bool lastLive;
    private TimeSpan? lastHubNudge;
    private volatile IReadOnlyList<MonitorSessionView> snapshot = [];
    private volatile IReadOnlyList<MonitorSession> sessionList = [];
    private Action? sessionsChanged;
    private Action? activityChanged;

    public BabyMonitorRuntime(
        IBabyMonitorApiClient api,
        IDeviceUpdatesClient updates,
        ISessionService sessionService,
        IInstallationIdProvider installationIds,
        IBabyMonitorLocalStore store,
        IAlarmPlayer player,
        IDeadManSwitch deadMan,
        IWakeLock wakeLock,
        IBabyMonitorNotifier notifier,
        TimeProvider timeProvider,
        MonitorTimings timings)
    {
        lifetimeToken = lifetime.Token;
        this.api = api;
        this.updates = updates;
        this.sessionService = sessionService;
        this.store = store;
        this.player = player;
        this.deadMan = deadMan;
        this.wakeLock = wakeLock;
        this.notifier = notifier;
        this.timeProvider = timeProvider;
        this.timings = timings;
        lossRingAfter = timings.LossRingAfter;
        origin = timeProvider.GetTimestamp();
        localAtOrigin = timeProvider.GetLocalNow();
        heardLoad = new Lazy<Task>(LoadHeardAsync);
        installationId = new Lazy<Task<string>>(() => ResolveInstallationIdAsync(installationIds));

        updates.BabyMonitorMessageReceived += OnHubMessage;
        updates.Resynchronised += OnResynchronised;
        sessionService.SessionChanged += OnSessionChanged;
    }

    public IReadOnlyList<MonitorSessionView> Snapshot => snapshot;

    public bool HasLiveSessions => snapshot.Any(view => view.Phase != MonitorPhase.Off);

    public event Action? Changed
    {
        add => sessionsChanged += value;
        remove => sessionsChanged -= value;
    }

    event Action? IBabyMonitorActivity.LiveChanged
    {
        add => activityChanged += value;
        remove => activityChanged -= value;
    }

    public event Action<Guid>? ProfilesChanged;

    private TimeSpan Now => timeProvider.GetElapsedTime(origin);

    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] open;
            lock (pendingLock)
            {
                open = [.. pending.Where(task => !task.IsCompleted)];
            }

            if (open.Length == 0)
            {
                return;
            }

            await Task.WhenAll(open).ConfigureAwait(false);
        }
    }

    public async Task WhenTickIdleAsync()
    {
        while (true)
        {
            Task[] open;
            lock (pendingLock)
            {
                ticks.RemoveAll(task => task.IsCompleted);
                open = [.. ticks];
            }

            if (open.Length == 0)
            {
                return;
            }

            await Task.WhenAll(open).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
            return;

        updates.BabyMonitorMessageReceived -= OnHubMessage;
        updates.Resynchronised -= OnResynchronised;
        sessionService.SessionChanged -= OnSessionChanged;
        lock (stateLock)
        {
            tick?.Dispose();
            tick = null;
        }

        lifetime.Cancel();
        lifetime.Dispose();
    }

    public async Task<IReadOnlyList<Guid>> StartAsync(
        IReadOnlyList<BabyMonitorMyProfileResponse> profiles, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? existingProfileIds = null)
    {
        await EnsureOwnerAsync(sessionService.CurrentUser?.Id).ConfigureAwait(false);
        await heardLoad.Value.ConfigureAwait(false);
        var refused = new List<Guid>();
        var steps = new List<MonitorStep>();
        Batch batch;
        bool firstOfRun;
        var autoStopChangesAtRunStart = 0L;

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var liveCount = sessions.Values.Count(session => session.Lifecycle != MonitorLifecycle.Off);
            foreach (var profile in profiles.DistinctBy(p => p.Id))
            {
                sessions.TryGetValue(profile.Id, out var current);
                if (current is { Lifecycle: not MonitorLifecycle.Off })
                {
                    continue;
                }

                if (liveCount >= MaxRunning)
                {
                    refused.Add(profile.Id);
                    continue;
                }

                if (current is null)
                {
                    current = MonitorSession.Off(profile.Id, profile.Name);
                    order.Add(profile.Id);
                }

                slots[profile.Id] = LowestFreeSlot(profile.Id);
                var start = new StartRequested(profile.Name) { Heard = heard.GetValueOrDefault(profile.Id) };
                var step = BabyMonitorSessionMachine.Reduce(current, start, Now, timings);
                sessions[profile.Id] = step.Session;
                steps.Add(step);
                liveCount++;
            }

            if (steps.Count == 0)
            {
                return refused;
            }

            PublishSnapshot();
            batch = new Batch(steps, sessionList, RunningEntries(), null, LiveSessionIds());

            lock (stateLock)
            {
                firstOfRun = !runActive;
                runActive = true;
                if (firstOfRun)
                {
                    autoStopChangesAtRunStart = autoStopChanges;
                    Guarded(wakeLock.Acquire);
                    tick = timeProvider.CreateTimer(OnTimer, null, TickEvery, TickEvery);
                    nextStillOnAt = Now + StillOnEvery;
                }

                Guarded(() => deadMan.Arm(timeProvider.GetUtcNow() + DeadManLead));
            }

            await effectGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        try
        {
            RaiseActivityIfFlipped();
            sessionsChanged?.Invoke();

            if (firstOfRun)
            {
                var runSettings = await ReadSettingsAsync().ConfigureAwait(false);
                lock (stateLock)
                {
                    if (autoStopChanges == autoStopChangesAtRunStart)
                    {
                        armedAutoStop = runSettings.AutoStopAt;
                        autoStopAt = NextAutoStop(armedAutoStop);
                    }

                    disabledNoticePosted = false;
                }
            }

            var previousRun = await GuardedAsync(store.GetLastRunAsync).ConfigureAwait(false) ?? [];
            if (previousRun.Where(id => existingProfileIds?.Contains(id) ?? true).All(IsLive))
            {
                Guarded(notifier.CancelStopNotices);
            }

            await ApplyAsync(batch).ConfigureAwait(false);
        }
        finally
        {
            effectGate.Release();
        }

        return refused;
    }

    public async Task StopAsync(Guid profileId)
    {
        await ProcessAsync(profileId, new StopRequested(StopReason.User)).ConfigureAwait(false);
        var live = LiveIds();
        if (live.Count > 0)
        {
            await GuardedAsync(() => store.SetLastRunAsync(live)).ConfigureAwait(false);
        }
    }

    public async Task StopAllAsync(StopReason reason, TimeSpan deleteBudget)
    {
        foreach (var id in LiveIds())
        {
            await ProcessAsync(id, new StopRequested(reason)).ConfigureAwait(false);
        }

        await WithdrawEverythingAsync(stopPlayer: true).ConfigureAwait(false);

        Task[] open;
        lock (pendingLock)
        {
            deletes.RemoveAll(task => task.IsCompleted);
            open = [.. deletes];
        }

        if (open.Length > 0)
        {
            using var budget = new CancellationTokenSource();
            var expiry = Task.Delay(deleteBudget, timeProvider, budget.Token);
            await Task.WhenAny(Task.WhenAll(open), expiry).ConfigureAwait(false);
            await budget.CancelAsync().ConfigureAwait(false);
        }

        await GuardedAsync(() => store.SetRunningAsync([])).ConfigureAwait(false);
    }

    public Task AcknowledgeAsync(Guid profileId, Guid? episodeId) => ProcessAsync(profileId, new AcknowledgeRequested(episodeId));

    public Task SendTestAsync(Guid profileId) => ProcessAsync(profileId, new TestRequested());

    public async Task HandleNotificationActionAsync(Guid profileId, int slot, BabyMonitorNotificationAction? action, Guid? episodeId)
    {
        if (IsLive(profileId))
        {
            if (action == BabyMonitorNotificationAction.Acknowledge)
            {
                await ProcessAsync(profileId, new AcknowledgeRequested(episodeId)).ConfigureAwait(false);
            }

            return;
        }

        CancelAlarmUnlessLive(profileId, slot);
        if (action == BabyMonitorNotificationAction.Acknowledge && episodeId is { } episode)
        {
            await WithinNetworkTailAsync(async token =>
            {
                if (!await sessionService.ResolveAsync(SessionResolveBudget, timeProvider, token).ConfigureAwait(false))
                {
                    return;
                }

                try
                {
                    await api.AcknowledgeAsync(profileId, episode, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log("acknowledge from a notification failed", ex);
                }
                catch (OperationCanceledException)
                {
                }
            }).ConfigureAwait(false);
        }
    }

    public async Task OnDeadManFiredAsync()
    {
        var live = snapshot.Where(view => view.Phase != MonitorPhase.Off).ToList();
        if (live.Count == 0)
        {
            await ReconcileOrphansAsync(RuntimeNotice.StoppedWhileClosed, endOnServer: true).ConfigureAwait(false);
            return;
        }

        var items = live.Select(view => new BabyMonitorProblemItem(view.ProfileId, view.ProfileName, LossKind.NoServer, !view.LossLatch.Contains(LossKind.NoServer))).ToList();
        var text = BabyMonitorCopy.DeadManProblem;
        var content = new BabyMonitorProblemContent(items, text.Title, text.Body);
        var alert = Volatile.Read(ref appliedProblem) is null && items.Any(item => item.Alerts);

        Guarded(() => notifier.ShowProblem(content, alert));
        Interlocked.Exchange(ref appliedProblem, content);
        foreach (var view in live)
        {
            var id = view.ProfileId;
            _ = Track(() => ProcessAsync(id, new DeadManFired()));
        }
    }

    public Task OnBootCompletedAsync() => ReconcileOrphansAsync(RuntimeNotice.Rebooted, endOnServer: false);

    public Task OnPackageReplacedAsync() => ReconcileOrphansAsync(RuntimeNotice.Updated, endOnServer: false);

    private void ShowStopNotice(RuntimeNotice notice)
    {
        var text = BabyMonitorCopy.Notice(notice);
        Guarded(() => notifier.ShowStopNotice(text.Title, text.Body));
    }

    public Task ReconcileOrphansAsync() => ReconcileOrphansAsync(RuntimeNotice.Orphaned, endOnServer: true);

    private async Task ReconcileOrphansAsync(RuntimeNotice notice, bool endOnServer)
    {
        List<BabyMonitorRunningEntry> orphans;
        await effectGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var entries = await GuardedAsync(store.GetRunningAsync).ConfigureAwait(false) ?? [];
            orphans = [.. entries.Where(entry => !IsLive(entry.ProfileId))];
            if (orphans.Count == 0)
            {
                if (!HasLiveSessions)
                {
                    CancelProblemNotification();
                }

                return;
            }

            foreach (var orphan in orphans)
            {
                CancelAlarmUnlessLive(orphan.ProfileId, orphan.Slot);
            }

            if (!HasLiveSessions)
            {
                CancelProblemNotification();
                Guarded(deadMan.Disarm);
            }

            ShowStopNotice(notice);
            var remaining = entries.Where(entry => orphans.All(orphan => orphan.ProfileId != entry.ProfileId)).ToList();
            await GuardedAsync(() => store.SetRunningAsync(remaining)).ConfigureAwait(false);
        }
        finally
        {
            effectGate.Release();
        }

        if (!endOnServer)
        {
            return;
        }

        await WithinNetworkTailAsync(async token =>
        {
            if (await sessionService.ResolveAsync(SessionResolveBudget, timeProvider, token).ConfigureAwait(false))
            {
                await Task.WhenAll(orphans.Where(entry => entry.SessionId is not null).Select(entry => EndQuietlyAsync(entry, token))).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private async Task WithinNetworkTailAsync(Func<CancellationToken, Task> work)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        var running = work(budget.Token);
        var expiry = Task.Delay(NetworkTailBudget, timeProvider, budget.Token);
        await Task.WhenAny(running, expiry).ConfigureAwait(false);
        await budget.CancelAsync().ConfigureAwait(false);
    }

    public async Task EnsureOwnerAsync(Guid? userId)
    {
        if (userId is not { } user)
        {
            return;
        }

        await ownerGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var owner = await GuardedAsync(store.GetOwnerAsync).ConfigureAwait(false);
            if (owner == user)
            {
                return;
            }

            if (owner is not null)
            {
                await heardLoad.Value.ConfigureAwait(false);
                foreach (var id in LiveIds())
                {
                    await ProcessAsync(id, new StopRequested(StopReason.OwnerChanged)).ConfigureAwait(false);
                }

                await WithdrawEverythingAsync(stopPlayer: false).ConfigureAwait(false);
                await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    heard.Clear();
                }
                finally
                {
                    gate.Release();
                }

                await GuardedAsync(store.ClearAsync).ConfigureAwait(false);
            }

            await GuardedAsync(() => store.SetOwnerAsync(user)).ConfigureAwait(false);
        }
        finally
        {
            ownerGate.Release();
        }
    }

    private sealed record Batch(
        IReadOnlyList<MonitorStep> Steps,
        IReadOnlyList<MonitorSession> Sessions,
        IReadOnlyList<BabyMonitorRunningEntry>? Running,
        IReadOnlyList<BabyMonitorHeardEntry>? Heard,
        IReadOnlyList<Guid>? LastRun = null);

    private async Task ProcessAsync(Guid profileId, MonitorInput input)
    {
        Batch batch;
        bool viewsChanged;

        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!sessions.TryGetValue(profileId, out var before))
            {
                return;
            }

            var anotherRoomRings = sessions.Values.Any(session => session.ProfileId != profileId && session.Ring is not null);
            var step = BabyMonitorSessionMachine.Reduce(before, input, Now, timings, anotherRoomRings);
            sessions[profileId] = step.Session;
            TellOtherRooms(step);
            if (step.Session.Lifecycle == MonitorLifecycle.Off)
            {
                slots.TryRemove(profileId, out _);
            }

            viewsChanged = PublishSnapshot();
            var running = before.Lifecycle != step.Session.Lifecycle || before.SessionId != step.Session.SessionId ? RunningEntries() : null;
            batch = new Batch([step], sessionList, running, RememberHeard(step.Session));
            await effectGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        try
        {
            await ApplyAsync(batch).ConfigureAwait(false);
        }
        finally
        {
            effectGate.Release();
        }

        RaiseActivityIfFlipped();
        if (viewsChanged)
        {
            sessionsChanged?.Invoke();
        }
    }

    private void TellOtherRooms(MonitorStep step)
    {
        if (step.Effects.OfType<RingStarted>().FirstOrDefault() is not { } ring)
        {
            return;
        }

        foreach (var id in order.Where(id => id != ring.ProfileId))
        {
            sessions[id] = BabyMonitorSessionMachine.AfterRingInAnotherRoom(sessions[id], ring.Kind);
        }
    }

    private List<BabyMonitorHeardEntry>? RememberHeard(MonitorSession session)
    {
        if (session.Heard is not { } now)
        {
            return null;
        }

        if (heard.TryGetValue(session.ProfileId, out var known) && known.EpisodeId == now.EpisodeId && known.RingCount >= now.RingCount)
        {
            return null;
        }

        heard[session.ProfileId] = new BabyMonitorHeardEntry(session.ProfileId, now.EpisodeId, now.RingCount);
        return [.. heard.Values];
    }

    private async Task ApplyAsync(Batch batch)
    {
        var rings = new List<RingStarted>();
        foreach (var step in batch.Steps)
        {
            RunEffects(step, rings);
        }

        Present(batch.Sessions, [.. rings.Select(ring => ring.ProfileId)]);
        await ApplyPlayerAsync(rings, batch.Sessions).ConfigureAwait(false);

        if (batch.Running is not null)
        {
            await GuardedAsync(() => store.SetRunningAsync(batch.Running)).ConfigureAwait(false);
        }

        if (batch.LastRun is not null)
        {
            await GuardedAsync(() => store.SetLastRunAsync(batch.LastRun)).ConfigureAwait(false);
        }

        if (batch.Heard is not null)
        {
            await GuardedAsync(() => store.SetHeardAsync(batch.Heard)).ConfigureAwait(false);
        }
    }

    private void RunEffects(MonitorStep step, List<RingStarted> rings)
    {
        foreach (var effect in step.Effects)
        {
            try
            {
                Execute(effect, step.Session, rings);
            }
            catch (Exception ex)
            {
                Log($"effect {effect.GetType().Name} failed", ex);
            }
        }
    }

    private void Execute(MonitorEffect effect, MonitorSession session, List<RingStarted> rings)
    {
        switch (effect)
        {
            case PostSession or PutHeartbeat or PostAcknowledge or PostTestAlert:
                Request(effect);
                break;
            case DeleteSession end:
                TrackDelete(end);
                break;
            case RingStarted ring:
                rings.Add(ring);
                break;
            case ShowNotice notice:
                var info = BabyMonitorCopy.Notice(notice.Kind, session.ProfileName, notice.Subject);
                notifier.ShowInfo(info.Title, info.Body);
                break;
            case ContactSucceeded:
                deadMan.Arm(timeProvider.GetUtcNow() + DeadManLead);
                NudgeHubIfDown();
                break;
            case SessionStopped stopped:
                if (stopped.Reason == StopReason.Disabled)
                {
                    StopEveryoneBecauseDisabled(stopped.ProfileId);
                }

                FinishRunIfIdle();
                break;
            case RefreshProfiles refresh:
                ProfilesChanged?.Invoke(refresh.ProfileId);
                break;
        }
    }

    private void Present(IReadOnlyList<MonitorSession> list, IReadOnlyCollection<Guid> ringProfiles)
    {
        foreach (var session in list)
        {
            PresentAlarm(session, list, ringProfiles);
        }

        PresentProblem(list);
    }

    private void PresentAlarm(MonitorSession session, IReadOnlyList<MonitorSession> list, IReadOnlyCollection<Guid> ringProfiles)
    {
        var content = BabyMonitorPresentation.Alarm(session, SlotOf(session.ProfileId), localAtOrigin, list);
        appliedAlarms.TryGetValue(session.ProfileId, out var shown);
        if (content is null)
        {
            if (shown is not null)
            {
                Guarded(() => notifier.CancelAlarm(shown.ProfileId, shown.Slot));
                appliedAlarms.Remove(session.ProfileId);
            }

            return;
        }

        if (shown is not null && shown.Slot != content.Slot)
        {
            Guarded(() => notifier.CancelAlarm(shown.ProfileId, shown.Slot));
        }

        var alert = ringProfiles.Contains(session.ProfileId);
        if (alert || shown != content)
        {
            Guarded(() => notifier.ShowAlarm(content, alert));
            appliedAlarms[session.ProfileId] = content;
        }
    }

    private void PresentProblem(IReadOnlyList<MonitorSession> list)
    {
        var problem = BabyMonitorPresentation.Problem(list);
        var applied = Volatile.Read(ref appliedProblem);
        if (problem is null)
        {
            if (applied is not null)
            {
                CancelProblemNotification();
            }
        }
        else if (!BabyMonitorPresentation.Same(problem, applied))
        {
            var alert = applied is null && problem.Items.Any(item => item.Alerts);
            Guarded(() => notifier.ShowProblem(problem, alert));
            Interlocked.Exchange(ref appliedProblem, problem);
        }
    }

    private void CancelProblemNotification()
    {
        Guarded(notifier.CancelProblem);
        Interlocked.Exchange(ref appliedProblem, null);
    }

    private void CancelAlarmUnlessLive(Guid profileId, int slot)
    {
        if (!snapshot.Any(view => view.Phase != MonitorPhase.Off && SlotOf(view.ProfileId) == slot))
        {
            Guarded(() => notifier.CancelAlarm(profileId, slot));
        }
    }

    private async Task WithdrawEverythingAsync(bool stopPlayer)
    {
        await effectGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            Guarded(notifier.CancelAll);
            appliedAlarms.Clear();
            Interlocked.Exchange(ref appliedProblem, null);
            if (stopPlayer)
            {
                Guarded(player.Stop);
            }
        }
        finally
        {
            effectGate.Release();
        }
    }

    private async Task ApplyPlayerAsync(IReadOnlyList<RingStarted> rings, IReadOnlyList<MonitorSession> list)
    {
        try
        {
            if (rings.Count > 0)
            {
                var ringSettings = await ReadSettingsAsync().ConfigureAwait(false);
                foreach (var ring in rings)
                {
                    player.Play(ring.Kind == RingKind.Lost ? ringSettings with { Sound = AlarmSound.Chime } : ringSettings, timings.CapOf(ring.Kind));
                }
            }

            if (!list.Any(session => session.Lifecycle != MonitorLifecycle.Off && session.Ring is not null) && player.IsPlaying)
            {
                player.Stop();
            }
        }
        catch (Exception ex)
        {
            Log("alarm player failed", ex);
        }
    }

    private void Request(MonitorEffect effect) => Track(async () =>
    {
        MonitorInput answer;
        try
        {
            answer = Stamped(await CallAsync(effect, lifetimeToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log($"{effect.GetType().Name} threw", ex);
            answer = Failure(effect);
        }

        await ProcessAsync(effect.ProfileId, answer).ConfigureAwait(false);
    });

    private MonitorInput Stamped(MonitorInput answer) => answer switch
    {
        StartAnswered started => started with { ReceivedAt = Now },
        HeartbeatAnswered beat => beat with { ReceivedAt = Now },
        _ => answer,
    };

    private async Task<MonitorInput> CallAsync(MonitorEffect effect, CancellationToken cancellationToken)
    {
        switch (effect)
        {
            case PostSession post:
                var id = await installationId.Value.ConfigureAwait(false);
                return new StartAnswered(post.Seq, await api.StartSessionAsync(post.ProfileId, id, cancellationToken).ConfigureAwait(false));
            case PutHeartbeat beat:
                return new HeartbeatAnswered(beat.Seq, await api.HeartbeatAsync(beat.ProfileId, beat.SessionId, cancellationToken).ConfigureAwait(false));
            case PostAcknowledge ack:
                return new AcknowledgeAnswered(ack.EpisodeId, await api.AcknowledgeAsync(ack.ProfileId, ack.EpisodeId, cancellationToken).ConfigureAwait(false));
            case PostTestAlert test:
                return new TestAnswered(await api.RequestTestAlertAsync(test.ProfileId, test.SessionId, cancellationToken).ConfigureAwait(false));
            default:
                throw new InvalidOperationException($"{effect.GetType().Name} is not a request.");
        }
    }

    private static MonitorInput Failure(MonitorEffect effect) => effect switch
    {
        PostSession post => new StartAnswered(post.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(ApiOutcomeKind.NetworkFailure)),
        PutHeartbeat beat => new HeartbeatAnswered(beat.Seq, ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.NetworkFailure)),
        PostAcknowledge ack => new AcknowledgeAnswered(ack.EpisodeId, ApiOutcomeKind.NetworkFailure),
        _ => new TestAnswered(ApiOutcomeKind.NetworkFailure),
    };

    private void TrackDelete(DeleteSession end)
    {
        var task = Track(async () =>
        {
            try
            {
                await api.EndSessionAsync(end.ProfileId, end.SessionId, lifetimeToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("ending a session failed", ex);
            }
        });
        lock (pendingLock)
        {
            deletes.Add(task);
        }
    }

    private async Task EndQuietlyAsync(BabyMonitorRunningEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            await api.EndSessionAsync(entry.ProfileId, entry.SessionId!.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("ending an orphaned session failed", ex);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<string> ResolveInstallationIdAsync(IInstallationIdProvider provider)
    {
        try
        {
            var read = await provider.GetAsync(lifetimeToken).WaitAsync(ApiBudget, timeProvider, lifetimeToken).ConfigureAwait(false);
            if (read is { Length: > 0 } stored)
            {
                return stored;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("reading the installation id failed", ex);
        }

        return Guid.NewGuid().ToString("N");
    }

    private void OnTimer(object? state)
    {
        if (Interlocked.CompareExchange(ref tickQueued, 1, 0) == 0)
        {
            var tickWork = Track(async () =>
            {
                Interlocked.Exchange(ref tickQueued, 0);
                await TickAsync().ConfigureAwait(false);
            });
            lock (pendingLock)
            {
                ticks.Add(tickWork);
            }

            tickWork.ContinueWith(
                finished =>
                {
                    lock (pendingLock)
                    {
                        ticks.Remove(finished);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task TickAsync()
    {
        bool autoStop;
        bool stillOn;
        lock (stateLock)
        {
            autoStop = autoStopAt is { } at && timeProvider.GetUtcNow() >= at;
            if (autoStop)
            {
                autoStopAt = null;
            }

            stillOn = nextStillOnAt is { } due && Now >= due;
            if (stillOn)
            {
                nextStillOnAt = Now + StillOnEvery;
            }
        }

        if (autoStop)
        {
            var at = armedAutoStop?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var text = BabyMonitorCopy.Notice(RuntimeNotice.AutoStop, at);
            Guarded(() => notifier.ShowInfo(text.Title, text.Body));
            foreach (var id in LiveIds())
            {
                await ProcessAsync(id, new StopRequested(StopReason.AutoStop)).ConfigureAwait(false);
            }

            return;
        }

        if (stillOn)
        {
            var text = BabyMonitorCopy.Notice(RuntimeNotice.StillOn);
            Guarded(() => notifier.ShowInfo(text.Title, text.Body));
        }

        if (snapshot.Any(view => view.Loss is not null))
        {
            var settings = await ReadSettingsAsync().ConfigureAwait(false);
            timings = timings with { LossRingAfter = settings.RingWhenBroken ? lossRingAfter : null };
        }

        foreach (var id in LiveIds())
        {
            await ProcessAsync(id, new Tick()).ConfigureAwait(false);
        }
    }

    private void OnHubMessage(BabyMonitorMessage message)
    {
        if (IsLive(message.ProfileId))
        {
            Track(() => ProcessAsync(message.ProfileId, new MessageArrived(message)));
        }
    }

    private void OnResynchronised() => Track(() => FeedAllAsync(new ConnectionRestored()));

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (e is SessionChangedEventArgs { IsAuthoritativeTeardown: false } && sessionService.IsAuthenticated)
        {
            Track(() => FeedAllAsync(new ConnectionRestored()));
        }
    }

    private void NudgeHubIfDown()
    {
        if (!sessionService.IsAuthenticated || updates.IsConnected)
        {
            return;
        }

        lock (stateLock)
        {
            if (lastHubNudge is { } last && Now - last < HubNudgeEvery)
            {
                return;
            }

            lastHubNudge = Now;
        }

        Track(async () =>
        {
            try
            {
                await updates.StartAsync(lifetimeToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("starting the hub failed", ex);
            }

            if (updates.IsConnected)
            {
                await FeedAllAsync(new ConnectionRestored()).ConfigureAwait(false);
            }
        });
    }

    private async Task FeedAllAsync(MonitorInput input)
    {
        foreach (var id in LiveIds())
        {
            await ProcessAsync(id, input).ConfigureAwait(false);
        }
    }

    private void StopEveryoneBecauseDisabled(Guid stoppedProfile)
    {
        bool post;
        lock (stateLock)
        {
            post = !disabledNoticePosted;
            disabledNoticePosted = true;
        }

        if (post)
        {
            var text = BabyMonitorCopy.Notice(RuntimeNotice.Disabled);
            notifier.ShowInfo(text.Title, text.Body);
        }

        foreach (var id in LiveIds().Where(id => id != stoppedProfile))
        {
            Track(() => ProcessAsync(id, new StopRequested(StopReason.Disabled)));
        }
    }

    private void FinishRunIfIdle()
    {
        lock (stateLock)
        {
            if (!runActive || HasLiveSessions)
            {
                return;
            }

            runActive = false;
            Guarded(wakeLock.Release);
            Guarded(deadMan.Disarm);
            tick?.Dispose();
            tick = null;
            autoStopAt = null;
            nextStillOnAt = null;
        }
    }

    private IReadOnlyList<MonitorSessionView> BuildSnapshot() => [.. order.Select(id => ViewOf(sessions[id]))];

    private bool PublishSnapshot()
    {
        var next = BuildSnapshot();
        var changed = !next.SequenceEqual(snapshot);
        snapshot = next;
        sessionList = [.. order.Select(id => sessions[id])];
        return changed;
    }

    private static MonitorSessionView ViewOf(MonitorSession session) => new(
        session.ProfileId, session.ProfileName, session.Phase, session.Ring?.Kind, session.Loss?.Kind, session.LastState,
        session.OpenEpisodeId, session.LastStop, session.LossLatch,
        BabyMonitorPresentation.HasAlarm(session));

    private List<Guid> LiveSessionIds() => [.. order.Where(id => sessions[id].Lifecycle != MonitorLifecycle.Off)];

    private async Task LoadHeardAsync()
    {
        var entries = await GuardedAsync(store.GetHeardAsync).ConfigureAwait(false);
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            foreach (var entry in entries ?? [])
            {
                heard.TryAdd(entry.ProfileId, entry);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private List<BabyMonitorRunningEntry> RunningEntries() => [.. order
        .Select(id => sessions[id])
        .Where(session => session.Lifecycle != MonitorLifecycle.Off)
        .Select(session => new BabyMonitorRunningEntry(session.ProfileId, session.ProfileName, session.SessionId, SlotOf(session.ProfileId)))];

    private List<Guid> LiveIds() => [.. snapshot.Where(view => view.Phase != MonitorPhase.Off).Select(view => view.ProfileId)];

    private bool IsLive(Guid profileId) => snapshot.Any(view => view.ProfileId == profileId && view.Phase != MonitorPhase.Off);

    private int SlotOf(Guid profileId) => slots.TryGetValue(profileId, out var slot) ? slot : 1;

    private int LowestFreeSlot(Guid profileId)
    {
        var taken = sessions.Values
            .Where(session => session.Lifecycle != MonitorLifecycle.Off && session.ProfileId != profileId)
            .Select(session => SlotOf(session.ProfileId))
            .ToHashSet();
        return Enumerable.Range(1, MaxRunning).FirstOrDefault(slot => !taken.Contains(slot), 1);
    }

    private void RaiseActivityIfFlipped()
    {
        bool flipped;
        lock (stateLock)
        {
            var live = HasLiveSessions;
            flipped = live != lastLive;
            lastLive = live;
        }

        if (flipped)
        {
            activityChanged?.Invoke();
        }
    }

    public void AutoStopChanged(TimeOnly? autoStopAt)
    {
        lock (stateLock)
        {
            if (!runActive)
            {
                return;
            }

            autoStopChanges++;
            armedAutoStop = autoStopAt;
            this.autoStopAt = NextAutoStop(autoStopAt);
        }
    }

    private DateTimeOffset? NextAutoStop(TimeOnly? at)
    {
        if (at is not { } time)
        {
            return null;
        }

        var zone = timeProvider.LocalTimeZone;
        var local = timeProvider.GetLocalNow();
        var candidate = local.Date + time.ToTimeSpan();
        if (new DateTimeOffset(candidate, zone.GetUtcOffset(candidate)) <= local)
        {
            candidate = candidate.AddDays(1);
        }

        while (zone.IsInvalidTime(candidate))
        {
            candidate = candidate.AddMinutes(1);
        }

        return new DateTimeOffset(candidate, zone.GetUtcOffset(candidate));
    }

    private async Task<BabyMonitorPhoneSettings> ReadSettingsAsync()
        => await GuardedAsync(store.GetSettingsAsync).ConfigureAwait(false) ?? BabyMonitorPhoneSettings.Default;

    private Task Track(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("background work failed", ex);
            }
        }, CancellationToken.None);
        lock (pendingLock)
        {
            pending.Add(task);
        }

        task.ContinueWith(
            finished =>
            {
                lock (pendingLock)
                {
                    pending.Remove(finished);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private static void Guarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log("a platform call failed", ex);
        }
    }

    private static async Task GuardedAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("a store call failed", ex);
        }
    }

    private static async Task<T?> GuardedAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("a store call failed", ex);
            return default;
        }
    }

    private static void Log(string what, Exception ex)
        => System.Diagnostics.Debug.WriteLine($"BabyMonitorRuntime: {what} — {ex.GetType().Name}: {ex.Message}");
}
