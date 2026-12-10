using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed partial class DeviceUpdatesClient : IDeviceUpdatesClient
{
    public const string SetDeviceStreamMethod = "SetDeviceStream";

    public static readonly TimeSpan ListRefreshSpread = TimeSpan.FromSeconds(5);

    private readonly ISessionManager sessionManager;
    private readonly ICookieSessionStore cookieSessionStore;
    private readonly IDeviceHubConnectionFactory connectionFactory;
    private readonly IMainThreadDispatcher mainThreadDispatcher;
    private readonly ILogger<DeviceUpdatesClient> logger;

    private readonly SemaphoreSlim gate = new(1, 1);
    private IDeviceHubConnection? connection;
    private volatile bool disposed;

    private readonly SemaphoreSlim streamGate = new(1, 1);
    private volatile bool appVisible = true;
    private int streamHolds;
    private volatile StreamState? stream;
    private bool hadConnection;
    private int unmuteRetryPending;

    private int streamChangeFailures;

    private readonly Dictionary<Guid, DateTimeOffset> appliedAvailabilityStamps = [];

    private readonly Lock listRefreshGate = new();
    private ScheduledListRefresh? scheduledListRefresh;

    public DeviceUpdatesClient(
        ISessionManager sessionManager,
        ICookieSessionStore cookieSessionStore,
        IDeviceHubConnectionFactory connectionFactory,
        IMainThreadDispatcher mainThreadDispatcher,
        ILogger<DeviceUpdatesClient> logger)
    {
        this.sessionManager = sessionManager;
        this.cookieSessionStore = cookieSessionStore;
        this.connectionFactory = connectionFactory;
        this.mainThreadDispatcher = mainThreadDispatcher;
        this.logger = logger;
    }

    public event Action<DeviceStateChangedEvent>? DeviceStateChanged;
    public event Action<DeviceAvailabilityChangedEvent>? DeviceAvailabilityChanged;
    public event Action<DeviceCommandStatusChangedEvent>? DeviceCommandStatusChanged;
    public event Action<AutomationNotificationEvent>? AutomationNotificationReceived;
    public event Action<BabyMonitorMessage>? BabyMonitorMessageReceived;
    public event Action? Resynchronised;
    public event Action? ListRefreshDue;

    public Func<Task> UnmuteRetryWait { get; init; } = () => Task.Delay(TimeSpan.FromSeconds(5));

    public TimeProvider ListRefreshClock { get; init; } = TimeProvider.System;

    public Func<double> ListRefreshSpreadFraction { get; init; } = Random.Shared.NextDouble;

    public bool IsConnected => !disposed && connection is { State: HubConnectionState.Connected };

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (disposed || connection is { State: HubConnectionState.Connected })
        {
            return;
        }

        if (!await TryAcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var built = false;
        try
        {
            if (disposed || connection is { State: not HubConnectionState.Disconnected })
            {
                return;
            }

            if (connection is not null)
            {
                await DisposeConnectionAsync().ConfigureAwait(false);
            }

            var hubUrl = new Uri(new Uri(sessionManager.BaseUrl), "/hubs/devices");
            var pending = connectionFactory.Create(hubUrl, cookieSessionStore.Container);
            pending.On<DeviceStateChangedEvent>("deviceStateChanged", e => mainThreadDispatcher.Post(() => DeviceStateChanged?.Invoke(e)));
            pending.On<DeviceAvailabilityChangedEvent>("deviceAvailabilityChanged", OnAvailabilityPush);
            pending.On<DeviceCommandStatusChangedEvent>("deviceCommandStatusChanged", e => mainThreadDispatcher.Post(() => DeviceCommandStatusChanged?.Invoke(e)));
            pending.On<AutomationNotificationEvent>("notification", e => mainThreadDispatcher.Post(() => AutomationNotificationReceived?.Invoke(e)));
            pending.On<BabyMonitorMessage>(BabyMonitorMessage.HubMethod, e => BabyMonitorMessageReceived?.Invoke(e));

            ForgetAvailabilityStamps();
            var state = new StreamState(pending, resyncOwed: hadConnection);
            pending.Reconnected += () => OnReconnected(state);
            pending.Reconnecting += error => logger.LogWarning(error, "Device hub connection lost; reconnecting");
            pending.Closed += OnClosed;
            connection = pending;

            try
            {
                await pending.StartAsync(cancellationToken).ConfigureAwait(false);
                stream = state;
                hadConnection = true;
                built = true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Device hub connect failed; realtime updates are off until the next start");
                await DisposeConnectionAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (built)
        {
            await ApplyStreamAsync().ConfigureAwait(false);
        }
    }

    public Task SetAppVisibleAsync(bool visible)
    {
        appVisible = visible;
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
        if (!await TryAcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (connection is null)
            {
                return;
            }

            try
            {
                await connection.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }

            await DisposeConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await StopAsync().ConfigureAwait(false);
        gate.Dispose();
    }

    private void OnReconnected(StreamState state)
    {
        logger.LogInformation("Device hub reconnected");
        ForgetAvailabilityStamps();
        _ = ResetAfterReconnectAsync(state);
    }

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

    private void OnClosed(Exception? error)
    {
        if (error is not null)
        {
            logger.LogWarning(error, "Device hub connection closed; realtime updates are off until the next start");
        }
    }

    private async Task ResetAfterReconnectAsync(StreamState state)
    {
        if (!await TryAcquireAsync(streamGate, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            state.ResyncOwed = true;
            state.ResyncAfterReconnect = true;
            state.ReconnectedWithoutId = state.Connection.ConnectionId is null;
        }
        finally
        {
            streamGate.Release();
        }

        await ApplyStreamAsync().ConfigureAwait(false);
    }

    private async Task ApplyStreamAsync()
    {
        if (!await TryAcquireAsync(streamGate, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var state = stream;
            if (disposed || state is null || state.Connection.State != HubConnectionState.Connected)
            {
                return;
            }

            var wanted = appVisible || Volatile.Read(ref streamHolds) > 0;
            state.Observe(state.Connection.ConnectionId);
            var send = wanted
                ? state.Server is ServerStream.Muted or ServerStream.Uncertain
                : state.Server is ServerStream.Flowing or ServerStream.Uncertain;
            if (send)
            {
                try
                {
                    await state.Connection.InvokeAsync(SetDeviceStreamMethod, wanted, CancellationToken.None).ConfigureAwait(false);
                    state.Server = wanted ? ServerStream.Flowing : ServerStream.Muted;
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
        finally
        {
            streamGate.Release();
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
            scheduled.Timer = ListRefreshClock.CreateTimer(OnListRefreshDue, scheduled, delay, Timeout.InfiniteTimeSpan);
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

    private Task<bool> TryAcquireAsync(CancellationToken cancellationToken) => TryAcquireAsync(gate, cancellationToken);

    private static async Task<bool> TryAcquireAsync(SemaphoreSlim semaphore, CancellationToken cancellationToken)
    {
        try
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task DisposeConnectionAsync()
    {
        if (connection is not null)
        {
            var dead = connection;
            connection = null;
            stream = null;
            await dead.DisposeAsync().ConfigureAwait(false);
        }
    }

    private enum ServerStream
    {
        Flowing,
        Muted,

        Uncertain,
    }

    private sealed class ScheduledListRefresh
    {
        public ITimer? Timer { get; set; }
    }

    private sealed class StreamState(IDeviceHubConnection connection, bool resyncOwed)
    {
        private string? observedConnectionId;

        public IDeviceHubConnection Connection { get; } = connection;

        public ServerStream Server { get; set; }

        public bool ResyncOwed { get; set; } = resyncOwed;

        public bool ResyncAfterReconnect { get; set; }

        public bool ReconnectedWithoutId { get; set; }

        public void Observe(string? serverConnectionId)
        {
            if (serverConnectionId is null ? ReconnectedWithoutId : serverConnectionId != observedConnectionId)
            {
                observedConnectionId = serverConnectionId;
                ReconnectedWithoutId = false;
                Server = ServerStream.Flowing;
            }
        }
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
}
