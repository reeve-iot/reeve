using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed partial class DeviceUpdatesClient : IDeviceUpdatesClient
{
    public const string SetDeviceStreamMethod = "SetDeviceStream";

    public static readonly TimeSpan ListRefreshSpread = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan VisibleRetryDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan HiddenRetryDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan InterruptionGrace = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ChangeCollectWindow = TimeSpan.FromMilliseconds(100);

    private readonly ISessionManager sessionManager;
    private readonly ICookieSessionStore cookieSessionStore;
    private readonly IDeviceHubConnectionFactory connectionFactory;
    private readonly IMainThreadDispatcher mainThreadDispatcher;
    private readonly INetworkAvailability network;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<DeviceUpdatesClient> logger;

    private readonly Lock loopGate = new();
    private ConnectionLoop? wantedLoop;
    private Task lastLoopEnded = Task.CompletedTask;
    private volatile TaskCompletionSource wake = NewSignal();
    private ITimer? interruptionTimer;
    private volatile bool interrupted;
    private volatile bool disposed;

    private readonly SemaphoreSlim streamGate = new(1, 1);
    private volatile bool appVisible = true;
    private int streamHolds;
    private volatile StreamState? stream;
    private bool framesMayBeMissed;
    private int unmuteRetryPending;

    private int streamChangeFailures;
    private int connectFailures;

    private readonly Dictionary<Guid, DateTimeOffset> appliedAvailabilityStamps = [];

    private readonly Lock changeGate = new();
    private ServerChanges? collected;
    private ITimer? changeTimer;

    private readonly Lock listRefreshGate = new();
    private ScheduledListRefresh? scheduledListRefresh;

    public DeviceUpdatesClient(
        ISessionManager sessionManager,
        ICookieSessionStore cookieSessionStore,
        IDeviceHubConnectionFactory connectionFactory,
        IMainThreadDispatcher mainThreadDispatcher,
        INetworkAvailability network,
        TimeProvider timeProvider,
        ILogger<DeviceUpdatesClient> logger)
    {
        this.sessionManager = sessionManager;
        this.cookieSessionStore = cookieSessionStore;
        this.connectionFactory = connectionFactory;
        this.mainThreadDispatcher = mainThreadDispatcher;
        this.network = network;
        this.timeProvider = timeProvider;
        this.logger = logger;
        network.BecameAvailable += Wake;
    }

    public event Action<DeviceStateChangedEvent>? DeviceStateChanged;

    public event Action<ServerChanges>? DataChanged;
    public event Action<DeviceAvailabilityChangedEvent>? DeviceAvailabilityChanged;
    public event Action<DeviceCommandStatusChangedEvent>? DeviceCommandStatusChanged;
    public event Action<AutomationNotificationEvent>? AutomationNotificationReceived;
    public event Action<BabyMonitorMessage>? BabyMonitorMessageReceived;
    public event Action? Resynchronised;
    public event Action? ListRefreshDue;
    public event Action? InterruptedChanged;

    public Func<Task> UnmuteRetryWait { get; init; } = () => Task.Delay(TimeSpan.FromSeconds(5));

    public Func<double> ListRefreshSpreadFraction { get; init; } = Random.Shared.NextDouble;

    public bool IsConnected => !disposed && stream is { Connection.State: HubConnectionState.Connected };

    public bool IsInterrupted => interrupted;

    public object? UnbrokenStream =>
        !disposed && stream is { Connection.State: HubConnectionState.Connected } current ? current.Unbroken : null;

    private bool StreamWanted => appVisible || Volatile.Read(ref streamHolds) > 0;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ConnectionLoop loop;
        lock (loopGate)
        {
            if (disposed || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (wantedLoop is null)
            {
                var started = new ConnectionLoop();
                var previousEnded = lastLoopEnded;
                wantedLoop = started;
                WatchForInterruption();
                lastLoopEnded = Task.Run(() => RunAsync(started, previousEnded), CancellationToken.None);
            }
            else
            {
                Wake();
            }

            loop = wantedLoop;
        }

        await loop.FirstTryEnded.Task.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public Task SetAppVisibleAsync(bool visible)
    {
        appVisible = visible;
        if (visible)
        {
            Wake();
        }

        return ApplyStreamAsync();
    }

    public IDisposable HoldDeviceStream()
    {
        Interlocked.Increment(ref streamHolds);
        _ = ApplyStreamAsync();
        return new StreamHold(this);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        DropScheduledListRefresh();
        DropCollectedChanges();
        ConnectionLoop? loop;
        Task ended;
        bool interruptionEnded;
        lock (loopGate)
        {
            loop = wantedLoop;
            wantedLoop = null;
            ended = lastLoopEnded;
            interruptionEnded = ClearInterruption();
        }

        if (interruptionEnded)
        {
            PostInterruptedChanged();
        }

        if (loop is not null)
        {
            await loop.StopRequested.CancelAsync().ConfigureAwait(false);
        }

        await ended.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        DropCollectedChanges();
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        network.BecameAvailable -= Wake;
        await StopAsync().ConfigureAwait(false);
    }

    private void Wake() => wake.TrySetResult();

    private async Task RunAsync(ConnectionLoop loop, Task previousEnded)
    {
        await previousEnded.ConfigureAwait(false);
        var stop = loop.StopRequested.Token;
        var refused = false;
        var replacesLostOne = false;
        while (!refused && !stop.IsCancellationRequested)
        {
            wake = NewSignal();
            refused = await HoldConnectionAsync(loop, replacesLostOne, stop).ConfigureAwait(false);
            replacesLostOne = true;
            loop.FirstTryEnded.TrySetResult();
            if (!refused)
            {
                await wake.Task.WaitAsync(StreamWanted ? VisibleRetryDelay : HiddenRetryDelay, timeProvider, stop)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        loop.FirstTryEnded.TrySetResult();
        if (refused)
        {
            _ = EndRefusedSessionAsync();
        }
    }

    private async Task<bool> HoldConnectionAsync(ConnectionLoop loop, bool replacesLostOne, CancellationToken stop)
    {
        var epoch = sessionManager.SessionEpoch;
        var resyncOwed = framesMayBeMissed;
        framesMayBeMissed = true;
        try
        {
            var closed = NewSignal();
            var connection = CreateConnection(closed);
            await using (connection.ConfigureAwait(false))
            {
                await ConnectAsync(connection, stop).ConfigureAwait(false);
                stream = new StreamState(connection) { ResyncOwed = resyncOwed, ResyncAfterReconnect = resyncOwed && replacesLostOne };
                EndInterruption();
                _ = EndFirstTryWithStreamAppliedAsync(loop);
                await closed.Task.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                stream = null;
                WatchForInterruption();
            }
        }
        catch (Exception ex)
        {
            if (stop.IsCancellationRequested)
            {
                LogStopped(logger, ex);
            }
            else if (ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } && EndRefusedLoop(loop, epoch))
            {
                logger.LogWarning(ex, "Device hub refused the session; realtime updates are off until the next sign-in");
                return true;
            }
            else
            {
                LogConnectFailed(logger, connectFailures++ == 0 ? LogLevel.Warning : LogLevel.Debug, ex);
            }
        }

        return false;
    }

    private IDeviceHubConnection CreateConnection(TaskCompletionSource closed)
    {
        var hubUrl = new Uri(new Uri(sessionManager.BaseUrl), "/hubs/devices");
        var connection = connectionFactory.Create(hubUrl, cookieSessionStore.Container);
        connection.On<DeviceStateChangedEvent>("deviceStateChanged", e => mainThreadDispatcher.Post(() => DeviceStateChanged?.Invoke(e)));
        connection.On<ChangedFrame>("changed", OnChanged);
        connection.On("changesMissed", OnChangesMissed);
        connection.On<DeviceAvailabilityChangedEvent>("deviceAvailabilityChanged", OnAvailabilityPush);
        connection.On<DeviceCommandStatusChangedEvent>("deviceCommandStatusChanged", e => mainThreadDispatcher.Post(() => DeviceCommandStatusChanged?.Invoke(e)));
        connection.On<AutomationNotificationEvent>("notification", e => mainThreadDispatcher.Post(() => AutomationNotificationReceived?.Invoke(e)));
        connection.On<BabyMonitorMessage>(BabyMonitorMessage.HubMethod, e => BabyMonitorMessageReceived?.Invoke(e));
        connection.Closed += error =>
        {
            if (error is not null)
            {
                logger.LogWarning(error, "Device hub connection lost; reconnecting");
            }

            closed.TrySetResult();
        };
        ForgetAvailabilityStamps();
        return connection;
    }

    private async Task ConnectAsync(IDeviceHubConnection connection, CancellationToken stop)
    {
        using var limit = new CancellationTokenSource(ConnectLimit, timeProvider);
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(stop, limit.Token);
        await connection.StartAsync(ends.Token).ConfigureAwait(false);
        if (connectFailures > 0)
        {
            LogConnectRecovered(logger, connectFailures);
            connectFailures = 0;
        }
    }

    private async Task EndFirstTryWithStreamAppliedAsync(ConnectionLoop loop)
    {
        try
        {
            await ApplyStreamAsync().ConfigureAwait(false);
        }
        finally
        {
            loop.FirstTryEnded.TrySetResult();
        }
    }

    private bool EndRefusedLoop(ConnectionLoop loop, int epoch)
    {
        lock (loopGate)
        {
            if (!ReferenceEquals(wantedLoop, loop) || sessionManager.SessionEpoch != epoch)
            {
                return false;
            }

            wantedLoop = null;
        }

        EndInterruption();
        return true;
    }

    private async Task EndRefusedSessionAsync()
    {
        if (!sessionManager.IsAuthenticated)
        {
            return;
        }

        try
        {
            await sessionManager.NotifyUnauthorizedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ending the refused session failed");
        }
    }

    private void WatchForInterruption()
    {
        lock (loopGate)
        {
            if (wantedLoop is not null)
            {
                interruptionTimer?.Dispose();
                interruptionTimer = timeProvider.CreateTimer(_ => OnInterruptionGraceOver(), null, InterruptionGrace, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnInterruptionGraceOver()
    {
        lock (loopGate)
        {
            if (wantedLoop is null || stream is not null || interrupted)
            {
                return;
            }

            interrupted = true;
        }

        PostInterruptedChanged();
    }

    private void EndInterruption()
    {
        bool ended;
        lock (loopGate)
        {
            ended = ClearInterruption();
        }

        if (ended)
        {
            PostInterruptedChanged();
        }
    }

    private bool ClearInterruption()
    {
        interruptionTimer?.Dispose();
        interruptionTimer = null;
        var ended = interrupted;
        interrupted = false;
        return ended;
    }

    private void PostInterruptedChanged() => mainThreadDispatcher.Post(() => InterruptedChanged?.Invoke());

    private void OnAvailabilityPush(DeviceAvailabilityChangedEvent e)
    {
        lock (appliedAvailabilityStamps)
        {
            if (appliedAvailabilityStamps.TryGetValue(e.DeviceId, out var applied) && e.UpdatedAtUtc < applied)
            {
                return;
            }

            appliedAvailabilityStamps[e.DeviceId] = e.UpdatedAtUtc;
        }

        mainThreadDispatcher.Post(() => DeviceAvailabilityChanged?.Invoke(e));
    }

    private void ForgetAvailabilityStamps()
    {
        lock (appliedAvailabilityStamps)
        {
            appliedAvailabilityStamps.Clear();
        }
    }

    private void OnChanged(ChangedFrame frame)
    {
        if (!Enum.TryParse<ChangeKind>(frame.Kind, out var kind))
        {
            return;
        }

        lock (changeGate)
        {
            if (disposed)
            {
                return;
            }

            if (collected is null)
            {
                collected = new ServerChanges();
                changeTimer = timeProvider.CreateTimer(_ => OnChangesDue(), null, ChangeCollectWindow, Timeout.InfiniteTimeSpan);
            }

            collected.Add(kind, frame.Ids);
        }
    }

    private void OnChangesDue()
    {
        ServerChanges? due;
        lock (changeGate)
        {
            due = collected;
            collected = null;
            changeTimer?.Dispose();
            changeTimer = null;
        }

        if (due is not null)
        {
            mainThreadDispatcher.Post(() => DataChanged?.Invoke(due));
        }
    }

    private void DropCollectedChanges()
    {
        lock (changeGate)
        {
            collected = null;
            changeTimer?.Dispose();
            changeTimer = null;
        }
    }

    private void OnChangesMissed()
    {
        if (stream is { Unbroken: not null } state)
        {
            state.Unbroken = new object();
        }

        mainThreadDispatcher.Post(() => Resynchronised?.Invoke());
        ScheduleListRefresh();
    }

    private async Task ApplyStreamAsync()
    {
        await streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = stream;
            if (disposed || state is null || state.Connection.State != HubConnectionState.Connected)
            {
                return;
            }

            var wanted = StreamWanted;
            var send = wanted
                ? state.Server is ServerStream.Muted or ServerStream.Uncertain
                : state.Server is ServerStream.Flowing or ServerStream.Uncertain;
            if (send)
            {
                await SendStreamStateAsync(state, wanted).ConfigureAwait(false);
            }

            PostResync(state);
        }
        finally
        {
            streamGate.Release();
        }
    }

    private async Task SendStreamStateAsync(StreamState state, bool wanted)
    {
        state.Unbroken = null;
        try
        {
            await state.Connection.InvokeAsync(SetDeviceStreamMethod, wanted, CancellationToken.None).ConfigureAwait(false);
            state.Server = wanted ? ServerStream.Flowing : ServerStream.Muted;
            state.Unbroken = wanted ? new object() : null;
            if (!wanted)
            {
                state.ResyncOwed = true;
                state.ResyncAfterReconnect = false;
            }

            if (streamChangeFailures > 0)
            {
                LogStreamChangeRecovered(logger, streamChangeFailures);
                streamChangeFailures = 0;
            }
        }
        catch (Exception ex)
        {
            var level = streamChangeFailures++ == 0 ? LogLevel.Warning : LogLevel.Debug;
            LogStreamChangeFailed(logger, level, ex, wanted ? "flowing" : "muted");
            state.Server = ServerStream.Uncertain;
            state.ResyncOwed = true;
            if (wanted)
            {
                _ = RetryApplyAsync();
            }
        }
    }

    private void PostResync(StreamState state)
    {
        if (state.Server is ServerStream.Flowing && state.ResyncOwed)
        {
            state.ResyncOwed = false;
            mainThreadDispatcher.Post(() => Resynchronised?.Invoke());
            if (state.ResyncAfterReconnect)
            {
                state.ResyncAfterReconnect = false;
                ScheduleListRefresh();
            }
            else
            {
                DropScheduledListRefresh();
                mainThreadDispatcher.Post(() => ListRefreshDue?.Invoke());
            }
        }
    }

    private void ScheduleListRefresh()
    {
        lock (listRefreshGate)
        {
            if (disposed || scheduledListRefresh is not null)
            {
                return;
            }

            var scheduled = new ScheduledListRefresh();
            scheduledListRefresh = scheduled;
            var delay = ListRefreshSpread * Math.Clamp(ListRefreshSpreadFraction(), 0, 1);
            scheduled.Timer = timeProvider.CreateTimer(OnListRefreshDue, scheduled, delay, Timeout.InfiniteTimeSpan);
            if (!ReferenceEquals(scheduledListRefresh, scheduled))
            {
                scheduled.Timer.Dispose();
            }
        }
    }

    private void OnListRefreshDue(object? state)
    {
        lock (listRefreshGate)
        {
            if (disposed || state is not ScheduledListRefresh due || !ReferenceEquals(scheduledListRefresh, due))
            {
                return;
            }

            scheduledListRefresh = null;
            due.Timer?.Dispose();
        }

        mainThreadDispatcher.Post(() => ListRefreshDue?.Invoke());
    }

    private void DropScheduledListRefresh()
    {
        lock (listRefreshGate)
        {
            scheduledListRefresh?.Timer?.Dispose();
            scheduledListRefresh = null;
        }
    }

    private async Task RetryApplyAsync()
    {
        if (Interlocked.Exchange(ref unmuteRetryPending, 1) == 1)
        {
            return;
        }

        await UnmuteRetryWait().ConfigureAwait(false);
        Volatile.Write(ref unmuteRetryPending, 0);
        await ApplyStreamAsync().ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private enum ServerStream
    {
        Flowing,
        Muted,

        Uncertain,
    }

    private sealed record ChangedFrame(string? Kind, IReadOnlyList<Guid>? Ids);

    private sealed class ScheduledListRefresh
    {
        public ITimer? Timer { get; set; }
    }

    private sealed class ConnectionLoop
    {
        public CancellationTokenSource StopRequested { get; } = new();

        public TaskCompletionSource FirstTryEnded { get; } = NewSignal();
    }

    private sealed class StreamState(IDeviceHubConnection connection)
    {
        private volatile object? unbroken = new();

        public object? Unbroken
        {
            get => unbroken;
            set => unbroken = value;
        }

        public IDeviceHubConnection Connection { get; } = connection;

        public ServerStream Server { get; set; }

        public bool ResyncOwed { get; set; }

        public bool ResyncAfterReconnect { get; set; }
    }

    private sealed class StreamHold(DeviceUpdatesClient owner) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                Interlocked.Decrement(ref owner.streamHolds);
                _ = owner.ApplyStreamAsync();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Device stream change succeeded after {Failures} failed attempts")]
    private static partial void LogStreamChangeRecovered(ILogger logger, int failures);

    [LoggerMessage(Message = "Device stream change to {Wanted} failed")]
    private static partial void LogStreamChangeFailed(ILogger logger, LogLevel level, Exception exception, string wanted);

    [LoggerMessage(Message = "Device hub connect failed; trying again")]
    private static partial void LogConnectFailed(ILogger logger, LogLevel level, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Device hub connected after {Failures} failed attempts")]
    private static partial void LogConnectRecovered(ILogger logger, int failures);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Device hub connection stopped while it was opening or closing")]
    private static partial void LogStopped(ILogger logger, Exception exception);
}
