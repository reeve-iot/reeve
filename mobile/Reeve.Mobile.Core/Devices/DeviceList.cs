using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Devices;

public sealed class DeviceList : IDisposable
{
    public static readonly TimeSpan CurrentWithStream = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan CurrentWithoutStream = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan FetchLimit = TimeSpan.FromSeconds(30);

    private readonly IReeveApiClient apiClient;
    private readonly ISessionService sessionService;
    private readonly IDeviceUpdatesClient updatesClient;
    private readonly IMainThreadDispatcher dispatcher;
    private readonly TimeProvider timeProvider;

    private readonly Lock gate = new();
    private readonly List<LoggedChange> log = [];
    private DeviceListSnapshot snapshot = new DeviceListSnapshot.Empty();
    private SessionKey? heldFor;
    private Fetch? running;
    private long lastNumber;
    private long lastAnswerNumber;
    private long answeredFrom;
    private int runningReads;
    private int timesForgotten;

    public DeviceList(
        IReeveApiClient apiClient,
        ISessionService sessionService,
        IDeviceUpdatesClient updatesClient,
        IMainThreadDispatcher dispatcher,
        TimeProvider timeProvider)
    {
        this.apiClient = apiClient;
        this.sessionService = sessionService;
        this.updatesClient = updatesClient;
        this.dispatcher = dispatcher;
        this.timeProvider = timeProvider;

        updatesClient.DeviceStateChanged += OnStateChanged;
        updatesClient.DeviceDefinitionChanged += OnDefinitionChanged;
        updatesClient.DeviceAvailabilityChanged += OnAvailabilityChanged;
        sessionService.SessionChanged += OnSessionChanged;
    }

    public event Action<DeviceListChange>? Changed;

    public DeviceListSnapshot Current => Volatile.Read(ref snapshot);

    public Task<DeviceListSnapshot.Answered> GetAsync(CancellationToken cancellationToken = default) =>
        ReadListAsync(heldWillDo: true, cancellationToken);

    public Task<DeviceListSnapshot.Answered> RefreshAsync(CancellationToken cancellationToken = default) =>
        ReadListAsync(heldWillDo: false, cancellationToken);

    public async Task<ListedDevice> ReadDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        long number;
        int forgottenBefore;
        lock (gate)
        {
            number = ++lastNumber;
            forgottenBefore = timesForgotten;
            runningReads++;
        }

        ListedDevice result;
        var patched = false;
        try
        {
            var detail = await apiClient.GetDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
            var readAt = timeProvider.GetUtcNow();
            ListedDevice Merge(ListedDevice entry) => new(
                DeviceSummaryPatch.Apply(entry.Summary, detail),
                detail.AvailabilityDescriptor is null ? entry.DescriptorReadAtUtc : readAt);

            lock (gate)
            {
                var applies = forgottenBefore == timesForgotten && number > answeredFrom;
                if (applies)
                {
                    if (runningReads > 1)
                    {
                        log.Add(new LoggedChange(number, deviceId, Merge));
                    }

                    patched = Patch(deviceId, entry => Replay(Merge(entry), number));
                }

                result = snapshot.Find(deviceId)
                    ?? Replay(new ListedDevice(detail.ToSummary(), readAt), number);
            }
        }
        finally
        {
            lock (gate)
            {
                EndRead();
            }
        }

        if (patched)
        {
            Raise(new DeviceListChange.DevicePatched(deviceId, FromServer: true));
        }

        return result;
    }

    public void Show(Guid deviceId, IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState) =>
        Change(
            deviceId,
            entry => entry with { Summary = entry.Summary with { CanonicalState = canonicalState } },
            fromServer: false);

    public void OfferSaved(IReadOnlyCollection<TypedDeviceSummaryResponse> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);

        var key = SignedInKey();
        lock (gate)
        {
            if (key is null || snapshot is not DeviceListSnapshot.Empty)
            {
                return;
            }

            heldFor = key;
            Volatile.Write(
                ref snapshot,
                new DeviceListSnapshot.Saved([.. devices.Select(device => new ListedDevice(device, DateTimeOffset.MinValue))]));
        }
    }

    public void Forget()
    {
        Fetch? abandoned;
        lock (gate)
        {
            abandoned = running;
            var held = snapshot is not DeviceListSnapshot.Empty;
            running = null;
            heldFor = null;
            log.Clear();
            timesForgotten++;
            Volatile.Write(ref snapshot, new DeviceListSnapshot.Empty());
            if (!held && abandoned is null)
            {
                return;
            }
        }

        abandoned?.Abandon();
        Raise(new DeviceListChange.Forgotten());
    }

    public void Dispose()
    {
        updatesClient.DeviceStateChanged -= OnStateChanged;
        updatesClient.DeviceDefinitionChanged -= OnDefinitionChanged;
        updatesClient.DeviceAvailabilityChanged -= OnAvailabilityChanged;
        sessionService.SessionChanged -= OnSessionChanged;
    }

    private async Task<DeviceListSnapshot.Answered> ReadListAsync(bool heldWillDo, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ForgetAnotherSession();

            var key = SignedInKey();
            Fetch fetch;
            Fetch? started = null;
            bool joins;
            lock (gate)
            {
                if (heldWillDo && snapshot is DeviceListSnapshot.Answered held && IsCurrent(held))
                {
                    return held;
                }

                if (running is null)
                {
                    running = started = new Fetch(key, ++lastNumber, updatesClient.UnbrokenStream, timeProvider);
                    runningReads++;
                }

                fetch = running;
                joins = started is not null || ReferenceEquals(fetch.Stream, updatesClient.UnbrokenStream);
                if (joins)
                {
                    fetch.Readers++;
                }
            }

            if (started is not null)
            {
                _ = RunAsync(started);
            }

            if (joins)
            {
                return await AwaitAsync(fetch, cancellationToken).ConfigureAwait(false);
            }

            await ((Task)fetch.Answer).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task RunAsync(Fetch fetch)
    {
        using var owned = fetch;
        DeviceListSnapshot.Answered? answered = null;
        Exception? failure = null;
        try
        {
            var devices = await apiClient.GetDevicesAsync(fetch.Cancellation)
                .WaitAsync(fetch.Cancellation)
                .ConfigureAwait(false);
            var key = SignedInKey();
            var readAt = timeProvider.GetUtcNow();
            lock (gate)
            {
                if (ReferenceEquals(running, fetch) && key is not null && key == fetch.Key)
                {
                    answeredFrom = fetch.Number;
                    heldFor = key;
                    answered = new DeviceListSnapshot.Answered(
                        [.. devices.Select(device => Replay(new ListedDevice(device, readAt), fetch.Number))],
                        ++lastAnswerNumber,
                        fetch.Stream,
                        readAt);
                    Volatile.Write(ref snapshot, answered);
                }
            }
        }
        catch (Exception ex)
        {
            failure = fetch.TimedOut ? new TimeoutException("The server did not answer in time.", ex) : ex;
        }

        lock (gate)
        {
            if (ReferenceEquals(running, fetch))
            {
                running = null;
            }

            EndRead();
        }

        if (answered is not null)
        {
            Raise(new DeviceListChange.Replaced());
            fetch.Succeed(answered);
        }
        else if (failure is not null)
        {
            fetch.Fail(failure);
        }
        else
        {
            fetch.Abandon();
        }
    }

    private async Task<DeviceListSnapshot.Answered> AwaitAsync(Fetch fetch, CancellationToken cancellationToken)
    {
        var left = new TaskCompletionSource<DeviceListSnapshot.Answered>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() =>
        {
            Leave(fetch);
            left.TrySetCanceled(cancellationToken);
        });

        var first = await Task.WhenAny(fetch.Answer, left.Task).ConfigureAwait(false);
        return await first.ConfigureAwait(false);
    }

    private void Leave(Fetch fetch)
    {
        lock (gate)
        {
            if (--fetch.Readers > 0 || !ReferenceEquals(running, fetch))
            {
                return;
            }

            running = null;
        }

        fetch.Abandon();
    }

    private bool IsCurrent(DeviceListSnapshot.Answered held)
    {
        var age = timeProvider.GetUtcNow() - held.FetchedAt;
        var stream = updatesClient.UnbrokenStream;
        return stream is null
            ? age < CurrentWithoutStream
            : ReferenceEquals(stream, held.Stream) && age < CurrentWithStream;
    }

    private void OnStateChanged(DeviceStateChangedEvent e) =>
        Change(e.DeviceId, entry => entry with { Summary = DeviceSummaryPatch.Apply(entry.Summary, e) }, fromServer: true);

    private void OnDefinitionChanged(DeviceDefinitionChangedEvent e)
    {
        var readAt = timeProvider.GetUtcNow();
        Change(e.DeviceId, entry => new ListedDevice(DeviceSummaryPatch.Apply(entry.Summary, e), readAt), fromServer: true);
    }

    private void OnAvailabilityChanged(DeviceAvailabilityChangedEvent e) =>
        Change(e.DeviceId, entry => entry with { Summary = DeviceSummaryPatch.Apply(entry.Summary, e) }, fromServer: true);

    private void Change(Guid deviceId, Func<ListedDevice, ListedDevice> change, bool fromServer)
    {
        bool patched;
        lock (gate)
        {
            var number = ++lastNumber;
            if (runningReads > 0)
            {
                log.Add(new LoggedChange(number, deviceId, change));
            }

            patched = Patch(deviceId, change);
        }

        if (patched)
        {
            Raise(new DeviceListChange.DevicePatched(deviceId, fromServer));
        }
    }

    private bool Patch(Guid deviceId, Func<ListedDevice, ListedDevice> change)
    {
        if (snapshot.Find(deviceId) is not { } entry)
        {
            return false;
        }

        Volatile.Write(ref snapshot, snapshot with { Devices = snapshot.Devices.Replace(entry, change(entry), ReferenceEqualityComparer.Instance) });
        return true;
    }

    private ListedDevice Replay(ListedDevice entry, long since) => log
        .Where(change => change.Number > since && change.DeviceId == entry.Summary.Id)
        .OrderBy(change => change.Number)
        .Aggregate(entry, (current, change) => change.Apply(current));

    private void EndRead()
    {
        if (--runningReads == 0)
        {
            log.Clear();
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e) => ForgetAnotherSession();

    private void ForgetAnotherSession()
    {
        var key = SignedInKey();
        bool stale;
        lock (gate)
        {
            stale = (heldFor is not null && heldFor != key) || (running is not null && running.Key != key);
        }

        if (stale)
        {
            Forget();
        }
    }

    private SessionKey? SignedInKey() =>
        sessionService.IsAuthenticated && sessionService.CurrentUser is { } user
            ? new SessionKey(sessionService.BaseUrl, user.Id)
            : null;

    private void Raise(DeviceListChange change) => dispatcher.Post(() => Changed?.Invoke(change));

    private sealed record SessionKey(string BaseUrl, Guid UserId);

    private sealed record LoggedChange(long Number, Guid DeviceId, Func<ListedDevice, ListedDevice> Apply);

    private sealed class Fetch : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private readonly CancellationTokenSource limit;
        private readonly CancellationTokenSource limited;
        private readonly TaskCompletionSource<DeviceListSnapshot.Answered> answer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken abandonment;
        private readonly Lock ending = new();
        private bool ended;

        public Fetch(SessionKey? key, long number, object? stream, TimeProvider timeProvider)
        {
            Key = key;
            Number = number;
            Stream = stream;
            abandonment = cancellation.Token;
            limit = new CancellationTokenSource(FetchLimit, timeProvider);
            limited = CancellationTokenSource.CreateLinkedTokenSource(abandonment, limit.Token);
            Cancellation = limited.Token;
        }

        public SessionKey? Key { get; }

        public long Number { get; }

        public object? Stream { get; }

        public CancellationToken Cancellation { get; }

        public int Readers { get; set; }

        public bool TimedOut => limit.IsCancellationRequested && !cancellation.IsCancellationRequested;

        public Task<DeviceListSnapshot.Answered> Answer => answer.Task;

        public void Succeed(DeviceListSnapshot.Answered answered) => answer.TrySetResult(answered);

        public void Fail(Exception failure)
        {
            if (answer.TrySetException(failure))
            {
                _ = answer.Task.Exception;
            }
        }

        public void Abandon()
        {
            lock (ending)
            {
                if (!ended)
                {
                    cancellation.Cancel();
                }
            }

            answer.TrySetCanceled(abandonment);
        }

        public void Dispose()
        {
            lock (ending)
            {
                ended = true;
                limited.Dispose();
                limit.Dispose();
                cancellation.Dispose();
            }
        }
    }
}
