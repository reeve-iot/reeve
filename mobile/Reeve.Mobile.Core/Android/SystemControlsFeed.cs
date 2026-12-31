using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Core.Android;

public sealed record PublishedSystemControl(SystemControlDescriptor Descriptor, DateTimeOffset DescriptorReadAtUtc);

internal sealed record DeviceProjectionResult(
    IReadOnlyList<SystemControlDescriptor> Projection,
    IReadOnlyList<SystemControlDescriptor> Retirements,
    bool ProjectionSucceeded = true);

public sealed class SystemControlsFeed : ISystemControlsFeed, ISignedOutControlsPublisher, IDisposable
{
    public static readonly TimeSpan CriticalityStalenessDeadline = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan CriticalityRereadTimeout = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan InitialSnapshotTimeout = TimeSpan.FromSeconds(20);

    public const string SignedOutControlId = "reeve:signed-out";

    public const string UnavailableControlMessage = "No longer available";

    public const string OfflineStatusMessage = "Unavailable";

    private readonly IReeveApiClient apiClient;
    private readonly ISessionService sessionService;
    private readonly IDeviceUpdatesClient updatesClient;
    private readonly DeviceList deviceList;
    private readonly Func<DateTimeOffset> clock;
    private readonly TimeSpan stalenessDeadline;
    private readonly TimeSpan rereadTimeout;
    private readonly TimeSpan snapshotTimeout;
    private readonly Action<string> log;

    private readonly object gate = new();

    private readonly Dictionary<Guid, bool> commandReadOwedByDevice = [];
    private readonly Dictionary<Guid, long> settleGenerations = [];
    private long lastSettleGeneration;
    private readonly Dictionary<string, PublishedSystemControl> published =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SystemControlSubscription> subscriptions = [];
    private readonly Dictionary<SystemControlSubscription, HashSet<string>> liveControlsBySubscription = [];
    private readonly Dictionary<SystemControlSubscription, int> pendingSnapshots = [];
    private long shownAnswer;
    private readonly Dictionary<(string ControlId, string CapabilityKey), Task<bool>> inFlightCriticality = [];

    private readonly List<CancellationTokenSource> inFlightSnapshotLoads = [];

    private string? houseName;
    private bool handlersAttached;

    private IDisposable? streamHold;
    private Task? startTask;
    private bool disposed;

    private bool signedOut;

    private int sessionEpoch;

    public SystemControlsFeed(
        IReeveApiClient apiClient,
        ISessionService sessionService,
        IDeviceUpdatesClient updatesClient,
        DeviceList deviceList,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? criticalityStalenessDeadline = null,
        TimeSpan? criticalityRereadTimeout = null,
        TimeSpan? initialSnapshotTimeout = null,
        Action<string>? log = null)
    {
        this.apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        this.sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        this.updatesClient = updatesClient ?? throw new ArgumentNullException(nameof(updatesClient));
        this.deviceList = deviceList ?? throw new ArgumentNullException(nameof(deviceList));
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.stalenessDeadline = criticalityStalenessDeadline ?? CriticalityStalenessDeadline;
        this.rereadTimeout = criticalityRereadTimeout ?? CriticalityRereadTimeout;
        this.snapshotTimeout = initialSnapshotTimeout ?? InitialSnapshotTimeout;
        this.log = log ?? (message => Debug.WriteLine(message));
    }


    public Func<Task> CommandSettleWait { get; set; } = () => Task.Delay(TimeSpan.FromSeconds(2));

    public async Task<SystemControlResponse> PerformAsync(
        string controlId,
        SystemControlActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!DeviceControlGangs.TryParseControlId(controlId, out var deviceId, out var channelIndex))
        {
            return SystemControlResponse.Fail;
        }

        var device = HeldDevice(deviceId)
            ?? await ReadDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null)
        {
            return SystemControlResponse.Fail;
        }

        var result = SystemControlCommandFactory.BuildCanonicalCommand(device, request, channelIndex);
        if (result.Command is null || result.ResolvedCapabilityKey is null)
        {
            return SystemControlResponse.Fail;
        }

        if (!request.IsChallengeConfirmed
            && await IsCriticalAsync(controlId, result.ResolvedCapabilityKey, cancellationToken).ConfigureAwait(false))
        {
            return SystemControlResponse.ChallengeAck;
        }

        await apiClient.SendCanonicalCommandAsync(deviceId, result.Command, cancellationToken).ConfigureAwait(false);
        RereadAfterCommand(deviceId);
        return SystemControlResponse.Ok;
    }

    private TypedDeviceSummaryResponse? HeldDevice(Guid deviceId) =>
        sessionService.IsAuthenticated && deviceList.Current is DeviceListSnapshot.Answered answered
            ? answered.Find(deviceId)?.Summary
            : null;

    private async Task<TypedDeviceSummaryResponse?> ReadDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        using var load = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        load.CancelAfter(snapshotTimeout);

        if (!sessionService.IsAuthenticated)
        {
            await EnsureSessionRehydratedAsync(load.Token).ConfigureAwait(false);
        }

        if (!sessionService.IsAuthenticated)
        {
            return null;
        }

        var epoch = BeginAuthenticatedLoad();

        var entry = await deviceList.ReadDeviceAsync(deviceId, load.Token).ConfigureAwait(false);
        lock (gate)
        {
            if (!MayPublish(epoch))
            {
                return null;
            }

            PostToSubscribers(PublishEntry(entry).Retirements);
        }

        return entry.Summary;
    }

    public void RereadAfterCommand(Guid deviceId)
    {
        long generation;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            generation = ++lastSettleGeneration;
            settleGenerations[deviceId] = generation;
        }

        RequestCommandRead(deviceId);
        _ = RereadOnceSettledAsync(deviceId, generation);
    }

    private async Task RereadOnceSettledAsync(Guid deviceId, long generation)
    {
        try
        {
            await CommandSettleWait().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log($"SystemControlsFeed: settle wait failed — {ex.GetType().Name}: {ex.Message}");
            return;
        }

        lock (gate)
        {
            if (generation != settleGenerations.GetValueOrDefault(deviceId))
            {
                return;
            }

            settleGenerations.Remove(deviceId);
        }

        RequestCommandRead(deviceId);
    }

    private void RequestCommandRead(Guid deviceId)
    {
        lock (gate)
        {
            if (disposed || subscriptions.Count == 0)
            {
                return;
            }

            if (commandReadOwedByDevice.ContainsKey(deviceId))
            {
                commandReadOwedByDevice[deviceId] = true;
                return;
            }

            commandReadOwedByDevice[deviceId] = false;
        }

        _ = RunCommandReadsAsync(deviceId);
    }

    private async Task RunCommandReadsAsync(Guid deviceId)
    {
        while (true)
        {
            await ReadAfterCommandAsync(deviceId).ConfigureAwait(false);
            lock (gate)
            {
                if (!commandReadOwedByDevice[deviceId])
                {
                    commandReadOwedByDevice.Remove(deviceId);
                    return;
                }

                commandReadOwedByDevice[deviceId] = false;
            }
        }
    }

    private async Task ReadAfterCommandAsync(Guid deviceId)
    {
        var load = new CancellationTokenSource(snapshotTimeout);
        lock (gate)
        {
            inFlightSnapshotLoads.Add(load);
        }

        try
        {
            await deviceList.ReadDeviceAsync(deviceId, load.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log($"SystemControlsFeed: post-command read failed — {ex.GetType().Name}: {ex.Message}; keeping the last frame.");
        }
        finally
        {
            lock (gate)
            {
                inFlightSnapshotLoads.Remove(load);
            }

            load.Dispose();
        }
    }

    private DeviceProjectionResult PublishEntry(ListedDevice entry)
    {
        var deviceId = entry.Summary.Id;
        if (!TryProjectSafely(entry.Summary, houseName, out var descriptors))
        {
            return new DeviceProjectionResult(PublishedForDevice(deviceId), [], ProjectionSucceeded: false);
        }

        foreach (var descriptor in descriptors)
        {
            published[descriptor.ControlId] = new PublishedSystemControl(descriptor, entry.DescriptorReadAtUtc);
        }

        return new DeviceProjectionResult(descriptors, RetireMissingControls(deviceId, descriptors));
    }

    private DeviceProjectionResult[] PublishAnswer(DeviceListSnapshot.Answered answered) =>
        answered.Devices.Select(PublishEntry).ToArray();

    private static List<SystemControlDescriptor> FrameFor(
        SystemControlSubscription subscription,
        IReadOnlyCollection<DeviceProjectionResult> results) =>
        WithUnresolvedControls(
            subscription,
            results
                .SelectMany(result => result.Projection.Concat(result.Retirements))
                .Where(descriptor => subscription.Wants(descriptor.ControlId))
                .ToList());

    private DeviceProjectionResult[] ShowAnswer(
        DeviceListSnapshot.Answered answered,
        SystemControlSubscription? except)
    {
        shownAnswer = answered.AnswerNumber;
        var results = PublishAnswer(answered);
        foreach (var subscription in subscriptions)
        {
            if (!ReferenceEquals(subscription, except)
                && !pendingSnapshots.ContainsKey(subscription)
                && subscription.ControlIds.Count > 0)
            {
                subscription.Post(FrameFor(subscription, results));
            }
        }

        return results;
    }

    private SystemControlDescriptor[] RetireMissingControls(
        Guid deviceId,
        IReadOnlyList<SystemControlDescriptor> current)
    {
        var present = new HashSet<string>(current.Select(d => d.ControlId), StringComparer.OrdinalIgnoreCase);
        var retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var subscription in subscriptions)
        {
            var live = liveControlsBySubscription[subscription];
            foreach (var descriptor in current.Where(d => subscription.Wants(d.ControlId)))
            {
                live.Add(descriptor.ControlId);
            }

            foreach (var id in live.Where(id =>
                         DeviceControlGangs.TryParseControlId(id, out var owner, out _) && owner == deviceId
                         && !present.Contains(id)).ToArray())
            {
                live.Remove(id);
                retired.Add(id);
            }
        }

        var retiredIds = retired.ToArray();
        foreach (var id in retiredIds)
        {
            published.Remove(id);
        }

        return retiredIds.Select(UnavailableControlPlaceholder).ToArray();
    }

    private SystemControlDescriptor[] PublishedForDevice(Guid deviceId) => published
        .Where(entry => DeviceControlGangs.TryParseControlId(entry.Key, out var owner, out _) && owner == deviceId)
        .Select(entry => entry.Value.Descriptor)
        .ToArray();

    public async Task<IReadOnlyList<SystemControlDescriptor>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        using var load = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        load.CancelAfter(snapshotTimeout);

        if (!sessionService.IsAuthenticated)
        {
            await EnsureSessionRehydratedAsync(load.Token).ConfigureAwait(false);
        }

        if (!sessionService.IsAuthenticated)
        {
            return [CataloguePlaceholder()];
        }

        var epoch = BeginAuthenticatedLoad();

        var answered = await deviceList.GetAsync(load.Token).ConfigureAwait(false);
        var house = await TryReadHouseNameAsync(load.Token).ConfigureAwait(false);

        lock (gate)
        {
            if (!MayPublish(epoch))
            {
                return [CataloguePlaceholder()];
            }

            houseName = house;
            var results = PublishAnswer(deviceList.Current as DeviceListSnapshot.Answered ?? answered);
            PostToSubscribers(results.SelectMany(result => result.Retirements).ToArray());
            return results.Where(result => result.ProjectionSucceeded).SelectMany(result => result.Projection).ToArray();
        }
    }


    public SystemControlSubscription Subscribe(
        IReadOnlyCollection<string> controlIds,
        Action<IReadOnlyList<SystemControlDescriptor>> onNext,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(controlIds);
        ArgumentNullException.ThrowIfNull(onNext);
        ArgumentNullException.ThrowIfNull(onError);

        var subscription = new SystemControlSubscription(controlIds, onNext, onError, Release);

        lock (gate)
        {
            if (disposed)
            {
                subscription.Dispose();
                return subscription;
            }

            subscriptions.Add(subscription);
            liveControlsBySubscription[subscription] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AttachHandlers();
        }

        EnqueueSnapshot(subscription);
        return subscription;
    }

    IDisposable ISystemControlsFeed.Subscribe(
        IReadOnlyCollection<string> controlIds,
        Action<IReadOnlyList<SystemControlDescriptor>> onNext,
        Action<Exception> onError) => Subscribe(controlIds, onNext, onError);

    private void EnqueueSnapshot(SystemControlSubscription subscription)
    {
        lock (gate)
        {
            pendingSnapshots[subscription] = pendingSnapshots.GetValueOrDefault(subscription) + 1;
        }

        subscription.Enqueue(async () =>
        {
            var owed = true;
            void Settle()
            {
                lock (gate)
                {
                    if (!owed)
                    {
                        return;
                    }

                    owed = false;
                    if (pendingSnapshots.GetValueOrDefault(subscription) > 1)
                    {
                        pendingSnapshots[subscription]--;
                    }
                    else
                    {
                        pendingSnapshots.Remove(subscription);
                    }
                }
            }

            try
            {
                await EmitInitialAsync(subscription, Settle).ConfigureAwait(false);
            }
            finally
            {
                Settle();
            }
        });
    }

    private async Task EmitInitialAsync(SystemControlSubscription subscription, Action settle)
    {
        var load = new CancellationTokenSource(snapshotTimeout);
        lock (gate)
        {
            inFlightSnapshotLoads.Add(load);
        }

        int? epoch = null;

        try
        {
            if (!sessionService.IsAuthenticated)
            {
                await EnsureSessionRehydratedAsync(load.Token).ConfigureAwait(false);
            }

            if (!sessionService.IsAuthenticated)
            {
                subscription.DeliverNow(SubscriptionPlaceholders(subscription));
                return;
            }

            var loadEpoch = BeginAuthenticatedLoad();
            epoch = loadEpoch;

            await EnsureStartedAsync().WaitAsync(load.Token).ConfigureAwait(false);

            var answered = await deviceList.GetAsync(load.Token).ConfigureAwait(false);
            var house = await TryReadHouseNameAsync(load.Token).ConfigureAwait(false);

            List<SystemControlDescriptor>? frame = null;
            lock (gate)
            {
                if (MayPublish(loadEpoch))
                {
                    houseName = house;
                    var latest = deviceList.Current as DeviceListSnapshot.Answered ?? answered;
                    DeviceProjectionResult[] results;
                    if (latest.AnswerNumber > shownAnswer)
                    {
                        results = ShowAnswer(latest, subscription);
                    }
                    else
                    {
                        results = PublishAnswer(latest);
                        PostToSubscribers(results.SelectMany(result => result.Retirements).ToArray(), subscription);
                    }

                    frame = FrameFor(subscription, results);
                    settle();
                }
            }

            subscription.DeliverNow(frame ?? (IReadOnlyList<SystemControlDescriptor>)SubscriptionPlaceholders(subscription));
        }
        catch (Exception ex)
        {
            if (epoch is not { } failedEpoch || !MayPublishNow(failedEpoch))
            {
                subscription.DeliverNow(SubscriptionPlaceholders(subscription));
            }
            else if (IsNonAuthoritativeFailure(ex))
            {
                log($"SystemControlsFeed: initial snapshot unavailable — {ex.GetType().Name}: {ex.Message}; " +
                    "publishing an offline frame and keeping the subscription alive.");
                subscription.DeliverNow(OfflineFrame(subscription));
            }
            else
            {
                subscription.FailNow(ex);
            }
        }
        finally
        {
            lock (gate)
            {
                inFlightSnapshotLoads.Remove(load);
            }

            load.Dispose();
        }
    }

    private int BeginAuthenticatedLoad()
    {
        lock (gate)
        {
            if (sessionService.IsAuthenticated)
            {
                signedOut = false;
            }

            return sessionEpoch;
        }
    }

    private bool MayPublish(int epoch) =>
        !disposed && !signedOut && epoch == sessionEpoch && sessionService.IsAuthenticated;

    private bool MayPublishNow(int epoch)
    {
        lock (gate)
        {
            return MayPublish(epoch);
        }
    }

    private Task EnsureStartedAsync()
    {
        lock (gate)
        {
            if (startTask is { IsCompleted: true } && !updatesClient.IsConnected)
            {
                startTask = null;
            }

            startTask ??= updatesClient.StartAsync();
            return startTask;
        }
    }


    private void OnListChanged(DeviceListChange change)
    {
        switch (change)
        {
            case DeviceListChange.DevicePatched patched:
                PublishPatched(patched.DeviceId);
                break;
            case DeviceListChange.Replaced:
                PublishReplaced();
                break;
        }
    }

    private void PublishPatched(Guid deviceId)
    {
        try
        {
            lock (gate)
            {
                if (disposed || signedOut || !sessionService.IsAuthenticated
                    || deviceList.Current is not DeviceListSnapshot.Answered answered
                    || answered.Find(deviceId) is not { } entry)
                {
                    return;
                }

                var result = PublishEntry(entry);
                if (result.ProjectionSucceeded)
                {
                    PostToSubscribers([.. result.Projection, .. result.Retirements]);
                }
            }
        }
        catch (Exception ex)
        {
            log($"SystemControlsFeed: dropped a push for {deviceId} — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void PublishReplaced()
    {
        lock (gate)
        {
            if (!disposed && !signedOut && sessionService.IsAuthenticated
                && deviceList.Current is DeviceListSnapshot.Answered answered
                && answered.AnswerNumber > shownAnswer)
            {
                ShowAnswer(answered, except: null);
            }
        }
    }

    private void PostToSubscribers(
        IReadOnlyCollection<SystemControlDescriptor> descriptors,
        SystemControlSubscription? except = null)
    {
        foreach (var subscription in subscriptions)
        {
            if (ReferenceEquals(subscription, except))
            {
                continue;
            }

            var matching = descriptors.Where(d => subscription.Wants(d.ControlId)).ToArray();
            if (matching.Length > 0)
            {
                subscription.Post(matching);
            }
        }
    }

    public bool TryGetPublished(string controlId, [MaybeNullWhen(false)] out SystemControlDescriptor descriptor)
    {
        if (!string.IsNullOrEmpty(controlId))
        {
            lock (gate)
            {
                if (!disposed && published.TryGetValue(controlId, out var entry))
                {
                    descriptor = entry.Descriptor;
                    return true;
                }
            }
        }

        descriptor = null;
        return false;
    }

    public bool TryGetPublishedRead(string controlId, [MaybeNullWhen(false)] out PublishedSystemControl entry)
    {
        if (!string.IsNullOrEmpty(controlId))
        {
            lock (gate)
            {
                if (!disposed && published.TryGetValue(controlId, out entry))
                {
                    return true;
                }
            }
        }

        entry = null;
        return false;
    }


    public Task<bool> IsCriticalAsync(
        string controlId,
        string capabilityKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(controlId) || string.IsNullOrEmpty(capabilityKey))
        {
            return Task.FromResult(true);
        }

        lock (gate)
        {
            if (published.TryGetValue(controlId, out var entry) && IsFresh(entry.DescriptorReadAtUtc))
            {
                return Task.FromResult(DeclaresCritical(entry.Descriptor, capabilityKey));
            }

            var key = (controlId, capabilityKey);
            if (inFlightCriticality.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            inFlightCriticality[key] = completion.Task;

            _ = Task.Run(async () =>
            {
                bool result;
                try
                {
                    result = await RereadAndDecideAsync(controlId, capabilityKey, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log($"SystemControlsFeed: criticality re-read for {controlId} failed — " +
                        $"{ex.GetType().Name}: {ex.Message}; failing closed.");
                    result = true;
                }

                lock (gate)
                {
                    inFlightCriticality.Remove(key);
                }

                completion.SetResult(result);
            }, CancellationToken.None);

            return completion.Task;
        }
    }

    private async Task<bool> RereadAndDecideAsync(
        string controlId,
        string capabilityKey,
        CancellationToken cancellationToken)
    {
        if (!DeviceControlGangs.TryParseControlId(controlId, out var deviceId, out _))
        {
            return true;
        }

        int epoch;
        lock (gate)
        {
            epoch = sessionEpoch;
        }

        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readCts.CancelAfter(rereadTimeout);
        using var timeoutCts = new CancellationTokenSource();

        var readTask = deviceList.ReadDeviceAsync(deviceId, readCts.Token);
        var timeoutTask = Task.Delay(rereadTimeout, timeoutCts.Token);

        try
        {
            if (await Task.WhenAny(readTask, timeoutTask).ConfigureAwait(false) != readTask)
            {
                _ = readTask.ContinueWith(
                    t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                log($"SystemControlsFeed: criticality re-read for {controlId} timed out after " +
                    $"{rereadTimeout.TotalMilliseconds:0} ms; failing closed.");
                return true;
            }
        }
        finally
        {
            await timeoutCts.CancelAsync().ConfigureAwait(false);
        }

        var read = await readTask.ConfigureAwait(false);
        DeviceProjectionResult result;

        lock (gate)
        {
            if (!MayPublish(epoch))
            {
                return true;
            }

            result = PublishEntry(read);
            PostToSubscribers(result.Retirements);
        }

        if (!result.ProjectionSucceeded)
        {
            return true;
        }

        var match = result.Projection.FirstOrDefault(d =>
            d.ControlId.Equals(controlId, StringComparison.OrdinalIgnoreCase));

        return match is null || DeclaresCritical(match, capabilityKey);
    }

    private bool IsFresh(DateTimeOffset readAtUtc)
    {
        var age = clock() - readAtUtc;

        return age >= TimeSpan.Zero && age < stalenessDeadline;
    }

    private static bool DeclaresCritical(SystemControlDescriptor descriptor, string capabilityKey) =>
        descriptor.CriticalCapabilityKeys.Contains(capabilityKey, StringComparer.OrdinalIgnoreCase);


    public async Task PublishSignedOutAsync()
    {
        SystemControlSubscription[] live;
        CancellationTokenSource[] loads;
        lock (gate)
        {
            live = subscriptions.ToArray();
            loads = inFlightSnapshotLoads.ToArray();

            signedOut = true;
            sessionEpoch++;

            published.Clear();
            foreach (var controls in liveControlsBySubscription.Values)
            {
                controls.Clear();
            }
            houseName = null;
        }

        deviceList.Forget();

        foreach (var load in loads)
        {
            try
            {
                await load.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        foreach (var subscription in live)
        {
            subscription.Post(SubscriptionPlaceholders(subscription));
        }

        foreach (var subscription in live)
        {
            await subscription.DrainAsync().ConfigureAwait(false);
        }
    }

    public Task PublishSignedInAsync()
    {
        SystemControlSubscription[] live;
        lock (gate)
        {
            if (!sessionService.IsAuthenticated)
            {
                return Task.CompletedTask;
            }

            signedOut = false;
            live = subscriptions.ToArray();
        }

        foreach (var subscription in live)
        {
            EnqueueSnapshot(subscription);
        }

        return Task.CompletedTask;
    }


    private static SystemControlDescriptor CataloguePlaceholder() => new(
        ControlId: SignedOutControlId,
        Title: SessionSurfaceCoordinator.SignedOutMessage,
        Subtitle: SessionSurfaceCoordinator.SignedOutMessage,
        Structure: null,
        Zone: null,
        DeviceTypeToken: string.Empty,
        TemplateKind: SystemControlTemplateKind.None,
        Range: null,
        IsOn: false,
        StatusText: null,
        AuthRequired: true,
        Status: SystemControlStatus.Unknown,
        CriticalCapabilityKeys: [],
        CapturedAtUtc: null);

    private static SystemControlDescriptor SubscriptionPlaceholder(string controlId) => new(
        ControlId: controlId,
        Title: SessionSurfaceCoordinator.SignedOutMessage,
        Subtitle: string.Empty,
        Structure: null,
        Zone: null,
        DeviceTypeToken: string.Empty,
        TemplateKind: SystemControlTemplateKind.None,
        Range: null,
        IsOn: false,
        StatusText: SessionSurfaceCoordinator.SignedOutMessage,
        AuthRequired: true,
        Status: SystemControlStatus.Disabled,
        CriticalCapabilityKeys: [],
        CapturedAtUtc: null);

    private static SystemControlDescriptor[] SubscriptionPlaceholders(
        SystemControlSubscription subscription) =>
        subscription.ControlIds.Select(SubscriptionPlaceholder).ToArray();

    private static SystemControlDescriptor UnavailableControlPlaceholder(string controlId) => new(
        ControlId: controlId,
        Title: UnavailableControlMessage,
        Subtitle: string.Empty,
        Structure: null,
        Zone: null,
        DeviceTypeToken: string.Empty,
        TemplateKind: SystemControlTemplateKind.None,
        Range: null,
        IsOn: false,
        StatusText: UnavailableControlMessage,
        AuthRequired: true,
        Status: SystemControlStatus.Disabled,
        CriticalCapabilityKeys: [],
        CapturedAtUtc: null);

    private static List<SystemControlDescriptor> WithUnresolvedControls(
        SystemControlSubscription subscription,
        List<SystemControlDescriptor> matching)
    {
        var resolved = new HashSet<string>(
            matching.Select(d => d.ControlId), StringComparer.OrdinalIgnoreCase);

        foreach (var controlId in subscription.ControlIds)
        {
            if (!resolved.Contains(controlId))
            {
                matching.Add(UnavailableControlPlaceholder(controlId));
            }
        }

        return matching;
    }

    private List<SystemControlDescriptor> OfflineFrame(SystemControlSubscription subscription)
    {
        var frame = new List<SystemControlDescriptor>(subscription.ControlIds.Count);

        lock (gate)
        {
            foreach (var controlId in subscription.ControlIds)
            {
                frame.Add(published.TryGetValue(controlId, out var entry)
                    ? entry.Descriptor with
                    {
                        TemplateKind = SystemControlTemplateKind.None,
                        Range = null,
                        Status = SystemControlStatus.Error,
                        StatusText = OfflineStatusMessage,
                    }
                    : new SystemControlDescriptor(
                        ControlId: controlId,
                        Title: OfflineStatusMessage,
                        Subtitle: string.Empty,
                        Structure: null,
                        Zone: null,
                        DeviceTypeToken: string.Empty,
                        TemplateKind: SystemControlTemplateKind.None,
                        Range: null,
                        IsOn: false,
                        StatusText: OfflineStatusMessage,
                        AuthRequired: true,
                        Status: SystemControlStatus.Error,
                        CriticalCapabilityKeys: [],
                        CapturedAtUtc: null));
            }
        }

        return frame;
    }

    private static bool IsNonAuthoritativeFailure(Exception exception) => exception
        is OperationCanceledException
        or HttpRequestException
        or TimeoutException;

    private async Task EnsureSessionRehydratedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await sessionService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log($"SystemControlsFeed: session rehydration failed — {ex.GetType().Name}: {ex.Message}; " +
                "treating the session as signed out.");
        }
    }


    private async Task<string?> TryReadHouseNameAsync(CancellationToken cancellationToken)
    {
        try
        {
            var home = await apiClient.GetHomeAsync(cancellationToken).ConfigureAwait(false);
            return home?.Name;
        }
        catch (Exception ex)
        {
            log($"SystemControlsFeed: house name unavailable — {ex.GetType().Name}: {ex.Message}; " +
                "publishing without a structure.");
            return null;
        }
    }

    private bool TryProjectSafely(
        TypedDeviceSummaryResponse device,
        string? house,
        out IReadOnlyList<SystemControlDescriptor> descriptors)
    {
        try
        {
            descriptors = SystemControlProjection.Project(device, house);
            return true;
        }
        catch (Exception ex)
        {
            log($"SystemControlsFeed: device {device.Id} could not be projected — " +
                $"{ex.GetType().Name}: {ex.Message}; skipped.");
            descriptors = [];
            return false;
        }
    }

    private void AttachHandlers()
    {
        if (handlersAttached)
        {
            return;
        }

        handlersAttached = true;
        deviceList.Changed += OnListChanged;
        updatesClient.Resynchronised += OnResynchronised;
        streamHold = updatesClient.HoldDeviceStream();
    }

    private void DetachHandlers()
    {
        if (!handlersAttached)
        {
            return;
        }

        handlersAttached = false;
        deviceList.Changed -= OnListChanged;
        updatesClient.Resynchronised -= OnResynchronised;
        streamHold?.Dispose();
        streamHold = null;
    }

    private void OnResynchronised() => RereadEverySubscription();

    private void RereadEverySubscription()
    {
        SystemControlSubscription[] live;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            live = subscriptions.ToArray();
        }

        foreach (var subscription in live)
        {
            EnqueueSnapshot(subscription);
        }
    }

    private void Release(SystemControlSubscription subscription)
    {
        lock (gate)
        {
            subscriptions.Remove(subscription);
            liveControlsBySubscription.Remove(subscription);
            pendingSnapshots.Remove(subscription);
            if (subscriptions.Count == 0)
            {
                DetachHandlers();
            }
        }
    }

    public void Dispose()
    {
        SystemControlSubscription[] live;
        CancellationTokenSource[] loads;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            live = subscriptions.ToArray();
            loads = inFlightSnapshotLoads.ToArray();
        }

        foreach (var load in loads)
        {
            try
            {
                load.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        foreach (var subscription in live)
        {
            subscription.Dispose();
        }

        lock (gate)
        {
            DetachHandlers();
        }
    }
}

public sealed class SystemControlSubscription : IDisposable
{
    private readonly HashSet<string> wanted;
    private readonly Action<IReadOnlyList<SystemControlDescriptor>> onNext;
    private readonly Action<Exception> onError;
    private readonly Action<SystemControlSubscription>? onDisposed;

    private readonly object gate = new();
    private readonly Queue<Func<Task>> queue = new();
    private readonly List<TaskCompletionSource> barriers = [];
    private readonly TaskCompletionSource tornDown = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool pumping;
    private bool disposed;
    private Task pump = Task.CompletedTask;

    internal SystemControlSubscription(
        IReadOnlyCollection<string> controlIds,
        Action<IReadOnlyList<SystemControlDescriptor>> onNext,
        Action<Exception> onError,
        Action<SystemControlSubscription>? onDisposed)
    {
        wanted = new HashSet<string>(controlIds, StringComparer.OrdinalIgnoreCase);
        ControlIds = wanted.ToArray();
        this.onNext = onNext;
        this.onError = onError;
        this.onDisposed = onDisposed;
    }

    public IReadOnlyList<string> ControlIds { get; }

    public bool Wants(string controlId) => wanted.Contains(controlId);

    public bool IsCancelled
    {
        get
        {
            lock (gate)
            {
                return disposed;
            }
        }
    }

    public Task DrainAsync()
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (gate)
        {
            if (disposed)
            {
                return tornDown.Task;
            }

            barriers.Add(barrier);
            queue.Enqueue(() =>
            {
                lock (gate)
                {
                    barriers.Remove(barrier);
                }

                barrier.TrySetResult();
                return Task.CompletedTask;
            });

            EnsurePumping();
        }

        return barrier.Task;
    }

    internal void Enqueue(Func<Task> work)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            queue.Enqueue(work);
            EnsurePumping();
        }
    }

    internal void Post(IReadOnlyList<SystemControlDescriptor> descriptors) => Enqueue(() =>
    {
        DeliverNow(descriptors);
        return Task.CompletedTask;
    });

    internal void DeliverNow(IReadOnlyList<SystemControlDescriptor> descriptors)
    {
        lock (gate)
        {
            if (!disposed)
            {
                onNext(descriptors);
            }
        }
    }

    internal void FailNow(Exception error)
    {
        TaskCompletionSource[] pendingBarriers;

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            queue.Clear();
            pendingBarriers = barriers.ToArray();
            barriers.Clear();

            try
            {
                onError(error);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"SystemControlSubscription: onError threw — {ex.GetType().Name}: {ex.Message}");
            }
        }

        CompleteTeardown(pendingBarriers);
    }

    private void CompleteTeardown(TaskCompletionSource[] pendingBarriers)
    {
        try
        {
            onDisposed?.Invoke(this);
        }
        finally
        {
            foreach (var barrier in pendingBarriers)
            {
                barrier.TrySetResult();
            }

            tornDown.TrySetResult();
        }
    }

    private void EnsurePumping()
    {
        if (pumping)
        {
            return;
        }

        pumping = true;
        pump = Task.Run(PumpAsync);
    }

    public Task WhenPumpIdleAsync()
    {
        lock (gate)
        {
            return pump;
        }
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            Func<Task> item;
            lock (gate)
            {
                if (queue.Count == 0)
                {
                    pumping = false;
                    return;
                }

                item = queue.Dequeue();
            }

            try
            {
                await item().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SystemControlSubscription: pump item failed — {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        TaskCompletionSource[] pendingBarriers;

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            queue.Clear();
            pendingBarriers = barriers.ToArray();
            barriers.Clear();
        }

        CompleteTeardown(pendingBarriers);
    }
}
