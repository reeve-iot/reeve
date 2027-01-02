using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Scenes;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels.Climate;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Core.ViewModels;

public sealed partial class DeviceDetailViewModel : ObservableObject, IDisposable
{
    private readonly IReeveApiClient apiClient;
    private readonly IOfflineCacheStore offlineCacheStore;
    private readonly IAppNavigator navigator;
    private readonly IDeviceUpdatesClient updatesClient;

    private readonly IFavouritesService? favourites;
    private readonly IChangeStripPresenter? changeStrip;
    private readonly TimeProvider timeProvider;

    private readonly IViewModeService viewModeService;

    private readonly IMainThreadDispatcher? mainThreadDispatcher;

    private readonly CriticalConfirmationState criticalConfirmation;
    private readonly DateTimeOffset confirmAnchorUtc;

    private ITimer? confirmExpiryTimer;

    private static readonly TimeSpan CommandSettleDelay = TimeSpan.FromSeconds(2);
    private ITimer? settleRereadTimer;

    public const string RemovedNotice = "This device was removed, or you can no longer see it.";

    private long lastTicket;
    private long rereadTicket;
    private bool rereadOwed;
    private Guid? rowsDeviceId;
    private long stateTicket;
    private Guid? oldCopyRead;
    private bool oldCopyAskedAgain;
    private long availabilityTicket;
    private long descriptorTicket;
    private long roomTicket;
    private long commandLogTicket;
    private readonly Dictionary<Guid, long> commandStatusTickets = [];

    private int viewEpoch;

    private readonly ILogger logger;

    private static readonly TimeSpan LevelThrottleInterval = TimeSpan.FromMilliseconds(100);
    private DateTimeOffset? lastLevelDispatchUtc;

    private bool vesselIsCritical;

    private readonly Navigation.DeviceSheetTarget? deviceSheetTarget;

    private readonly ISessionManager? sessionManager;

    private readonly IAppNotices? notices;

    private readonly JsonSerializerOptions serializerOptions = new(JsonSerializerDefaults.Web);
    private Guid? currentDeviceId;
    private (Guid DeviceId, IReadOnlyDictionary<string, string> Labels)? fetchedAreaLabels;
    private Guid? lastLoadedDeviceId;
    private CapabilityAvailabilityDescriptor? capabilityDescriptor;

    public DeviceDetailViewModel(IReeveApiClient apiClient, IOfflineCacheStore offlineCacheStore, IAppNavigator navigator, IDeviceUpdatesClient updatesClient,
        IViewModeService viewModeService,
        IFavouritesService? favourites = null, IChangeStripPresenter? changeStrip = null, TimeProvider? timeProvider = null,
        IMainThreadDispatcher? mainThreadDispatcher = null, TimeSpan? confirmWindow = null,
        Navigation.DeviceSheetTarget? deviceSheetTarget = null, ISessionManager? sessionManager = null,
        ILogger<DeviceDetailViewModel>? logger = null,
        ICameraStills? cameraStills = null, IAppNotices? notices = null)
    {
        Picture = new CameraPictureViewModel(cameraStills, timeProvider);
        this.logger = logger ?? NullLogger<DeviceDetailViewModel>.Instance;
        this.viewModeService = viewModeService;
        this.deviceSheetTarget = deviceSheetTarget;
        this.sessionManager = sessionManager;
        this.apiClient = apiClient;
        this.offlineCacheStore = offlineCacheStore;
        this.navigator = navigator;
        this.updatesClient = updatesClient;
        this.favourites = favourites;
        this.changeStrip = changeStrip;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.mainThreadDispatcher = mainThreadDispatcher;
        criticalConfirmation = new CriticalConfirmationState(confirmWindow);
        Vacuum = new VacuumSheetViewModel(SendVacuumValueAsync);
        confirmAnchorUtc = this.timeProvider.GetUtcNow();
        this.notices = notices;
        Climate = new ClimateSheetModel(
            SendClimateAsync,
            this.timeProvider,
            background: PostBackgroundNotice,
            isShown: () => currentDeviceId is not null);

        updatesClient.DeviceStateChanged += OnDeviceStateChanged;
        updatesClient.DataChanged += OnDataChanged;
        updatesClient.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;
        updatesClient.DeviceCommandStatusChanged += OnDeviceCommandStatusChanged;
        updatesClient.Resynchronised += OnResynchronised;
    }

    public ClimateSheetModel Climate { get; }

    public void Dispose()
    {
        updatesClient.DeviceStateChanged -= OnDeviceStateChanged;
        updatesClient.DataChanged -= OnDataChanged;
        updatesClient.DeviceAvailabilityChanged -= OnDeviceAvailabilityChanged;
        updatesClient.DeviceCommandStatusChanged -= OnDeviceCommandStatusChanged;
        updatesClient.Resynchronised -= OnResynchronised;
        CancelConfirmExpiry();
        Deactivate();
        Climate.Dispose();
        lastLoadedDeviceId = null;
    }

    public void Deactivate()
    {
        viewEpoch++;
        currentDeviceId = null;
        oldCopyRead = null;
        fullControlsDevice = null;
        Climate.Flush();
        CancelSettleReread();
        IsCameraFullScreen = false;
        Picture.Stop();
    }

    private Guid? ResumeIfActed()
    {
        if (currentDeviceId is null && lastLoadedDeviceId is Guid deviceId)
        {
            currentDeviceId = deviceId;
        }

        return currentDeviceId;
    }

    private void OnResynchronised()
    {
        if (currentDeviceId is Guid deviceId)
        {
            _ = LoadAsync(deviceId);
        }
    }

    [ObservableProperty]
    public partial TypedDeviceDetailResponse? Device { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsUsingOfflineData { get; set; }

    [ObservableProperty]
    public partial bool IsSendingCommand { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedCapabilityKey { get; set; }
    public ObservableCollection<DeviceStateEntry> StateEntries { get; } = [];

    public ObservableCollection<TimelineEntry> TimelineEntries { get; } = [];

    public ObservableCollection<SelectableOption> CapabilityOptions { get; } = [];

    public ObservableCollection<DeviceControlRow> ControlRows { get; } = [];

    public ObservableCollection<DeviceControlRow> ReadingRows { get; } = [];

    public ObservableCollection<CapabilityGroup> CameraGroups { get; } = [];

    [ObservableProperty]
    public partial DeviceControlRow? CameraStreamState { get; set; }

    public bool HasCameraStreamState => CameraStreamState is not null;

    partial void OnCameraStreamStateChanged(DeviceControlRow? value) => OnPropertyChanged(nameof(HasCameraStreamState));

    [ObservableProperty]
    public partial bool HasTypedControls { get; set; }

    [ObservableProperty]
    public partial bool HasControlRows { get; set; }

    [ObservableProperty]
    public partial bool HasReadingRows { get; set; }

    public bool ShowRawState => !HasTypedControls;

    partial void OnHasTypedControlsChanged(bool value) => OnPropertyChanged(nameof(ShowRawState));

    public bool CanControl => Device?.EffectiveAccess.CanControl == true && !IsSendingCommand;

    public async Task LoadAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (lastLoadedDeviceId != deviceId)
        {
            listedSilent = false;
            if (lastLoadedDeviceId is not null)
            {
                ResetConfirm();
            }
        }

        currentDeviceId = lastLoadedDeviceId = deviceId;
        if (fullControlsDevice != deviceId)
        {
            fullControlsDevice = null;
        }

        IsBusy = true;
        rereadOwed = false;
        var epoch = viewEpoch;
        StatusMessage = string.Empty;
        Task<IReadOnlyDictionary<string, string>?>? areaLabelsTask = null;

        try
        {
            await updatesClient.StartAsync(cancellationToken);
            var ticket = ++lastTicket;
            var detailTask = apiClient.GetDeviceAsync(deviceId, cancellationToken);
            var historyTask = apiClient.GetDeviceHistoryAsync(deviceId, null, cancellationToken: cancellationToken);
            var detail = await detailTask;
            areaLabelsTask = TryReadAreaLabelsAsync(detail, cancellationToken);
            var history = await historyTask;

            ApplyData(detail, history, ticket);
            IsUsingOfflineData = false;
            await offlineCacheStore.SaveDeviceAsync(new DeviceSnapshot(deviceId, detail, history, DateTimeOffset.UtcNow), cancellationToken);
        }
        catch (ApiException exception) when (exception.IsDeviceNotFound)
        {
            await CloseRemovedAsync(deviceId, epoch);
            return;
        }
        catch (Exception exception)
        {
            var cached = await offlineCacheStore.LoadDeviceAsync(deviceId, cancellationToken);
            if (cached is null)
            {
                Device = null;
                StateEntries.Clear();
                TimelineEntries.Clear();
                CapabilityOptions.Clear();
                ControlRows.Clear();
                ReadingRows.Clear();
                ClearCameraGroups();
                Climate.Clear();
                HasTypedControls = false;
                StatusMessage = exception.Message;
            }
            else
            {
                ApplyData(cached.Detail, cached.History, ticket: 0);
                IsUsingOfflineData = true;
                StatusMessage = $"Showing cached device data from {cached.CapturedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}.";
            }
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanControl));
        }

        await ReadListedSilentAsync(deviceId, cancellationToken);
        await ApplyAreaLabelsAsync(deviceId, areaLabelsTask);
        await SeedFavouriteAsync(deviceId);
        await RefreshViewModeAsync(cancellationToken);
        await RefreshChartSeriesAsync(cancellationToken);
        if (rereadOwed && IsShowing(deviceId, epoch))
        {
            rereadOwed = false;
            await ReadChangedAsync(deviceId);
        }
    }

    private async Task RefreshViewModeAsync(CancellationToken cancellationToken)
    {
        var before = viewModeService.Current;
        await viewModeService.RefreshIfOlderThanAsync(ViewModeMaxAge, cancellationToken);
        if (viewModeService.Current != before)
        {
            OnPropertyChanged(nameof(IsAdvancedMode));
            OnPropertyChanged(nameof(ReadingOverview));
            RefreshVacuum();
            RebuildCameraGroups();
        }
    }

    private static readonly TimeSpan ViewModeMaxAge = TimeSpan.FromMinutes(5);

    public bool IsAdvancedMode => viewModeService.Current == ViewMode.Advanced;

    public DeviceSheetHeader? Header { get; private set; }

    partial void OnDeviceChanged(TypedDeviceDetailResponse? value)
    {
        RefreshHeader();
        RefreshVacuum();
    }

    private bool listedSilent;

    private void RefreshHeader()
    {
        Header = Device is null ? null : DeviceSheetHeader.From(Device, timeProvider.GetUtcNow(), listedSilent);
        OnPropertyChanged(nameof(Header));
    }

    private async Task ReadListedSilentAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        try
        {
            var listed = (await offlineCacheStore.LoadDashboardAsync(cancellationToken))?.Devices.FirstOrDefault(d => d.Id == deviceId);
            listedSilent = listed?.Silent ?? false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return;
        }

        RefreshHeader();
        RefreshVacuum();
    }

    public VacuumSheetViewModel Vacuum { get; }

    private void RefreshVacuum()
    {
        var detail = Device;
        Vacuum.Update(detail is null
            ? VacuumSheet.None
            : VacuumSheet.From(
                DeviceReachability.ControllableDescriptor(detail),
                detail.CanonicalState,
                AreaNamingFor(detail),
                detail.EffectiveAccess.CanControl,
                DeviceReachability.IsUnreachable(detail.ToSummary(listedSilent)),
                viewModeService.Current));
    }

    private async Task<bool> SendVacuumValueAsync(DeviceCommandValue value)
    {
        if (capabilityDescriptor is null || Device?.EffectiveAccess.CanControl != true || ResumeIfActed() is null)
        {
            return false;
        }

        if (IsSendingCommand)
        {
            StatusMessage = "Another command is still being sent. Try again in a moment.";
            return false;
        }

        if (IsCapabilityCritical(value.Key))
        {
            await PressCapabilityAsync(value.Key, value);
            return false;
        }

        var accepted = await ExecuteCanonicalCommandAsync(DeviceCommand.Single(capabilityDescriptor.DeviceType, value), rereadOnRefusal: true);
        if (!accepted)
        {
            RefreshVacuum();
        }

        return accepted;
    }

    public SensorReadout ReadingOverview => SensorReadoutProjection.From(ReadingRows.OfType<ReadingControlRow>(), viewModeService.Current);

    public MoveToRoomViewModel RoomPickerFor(TypedDeviceDetailResponse device, DeviceList deviceList)
    {
        ArgumentNullException.ThrowIfNull(device);

        var picker = new MoveToRoomViewModel(apiClient, deviceList);
        picker.Initialize(device.Id, device.RoomId);
        picker.Moved = (roomId, roomName) => DispatchToMainThread(() => ShowRoom(device.Id, roomId, roomName));
        return picker;
    }

    private void ShowRoom(Guid deviceId, Guid? roomId, string? roomName)
    {
        if (deviceId != currentDeviceId || Device is not { } shown)
        {
            return;
        }

        roomTicket = ++lastTicket;
        Device = shown with { RoomId = roomId, RoomName = roomName };
    }

    private void OnDeviceStateChanged(DeviceStateChangedEvent e)
    {
        if (e.DeviceId != currentDeviceId || Device is null)
        {
            return;
        }

        if (DeviceSummaryPatch.SpokenByAnotherSource(Device.ActiveSourceId, e))
        {
            ReadOldCopy(e.DeviceId);
            return;
        }

        stateTicket = ++lastTicket;
        listedSilent = e.Silent ?? listedSilent;
        ApplyLiveDevice(Device with
        {
            State = e.State,
            CapturedAtUtc = e.CapturedAtUtc,
            LastSeenAtUtc = e.LastSeenAtUtc,
            Freshness = e.Freshness,
            CanonicalState = e.CanonicalState ?? Device.CanonicalState,
        });
    }

    private void ApplyLiveDevice(TypedDeviceDetailResponse updated)
    {
        Device = updated;
        ApplyState(updated.State);

        capabilityDescriptor = DeviceReachability.ControllableDescriptor(updated);

        if (!TryApplyTypedControlsInPlace(updated))
        {
            ApplyTypedControls(updated);
            return;
        }

        if (!IsLevelDispatchInFlight())
        {
            SeedLevelFromVessel();
        }

        RebuildLevelStops();
    }

    private void OnDataChanged(ServerChanges changes)
    {
        if (currentDeviceId is not Guid deviceId
            || !(changes.Concerns(ChangeKind.Device, deviceId) || changes.Has(ChangeKind.Room) || changes.Has(ChangeKind.Access)))
        {
            return;
        }

        if (IsBusy)
        {
            rereadOwed = true;
            return;
        }

        _ = ReadChangedAsync(deviceId);
    }

    private void ReadOldCopy(Guid deviceId)
    {
        if (IsBusy)
        {
            rereadOwed = true;
            return;
        }

        _ = ReadOldCopyAsync(deviceId);
    }

    private async Task ReadOldCopyAsync(Guid deviceId)
    {
        if (oldCopyRead == deviceId)
        {
            oldCopyAskedAgain = true;
            return;
        }

        oldCopyRead = deviceId;
        do
        {
            oldCopyAskedAgain = false;
            await ReadChangedAsync(deviceId);
        }
        while (oldCopyAskedAgain && oldCopyRead == deviceId);

        if (oldCopyRead == deviceId)
        {
            oldCopyRead = null;
        }
    }

    private async Task ReadChangedAsync(Guid deviceId)
    {
        var epoch = viewEpoch;
        try
        {
            await ChangedRead.OnceMoreAsync(() => ReadShownAsync(deviceId, epoch), timeProvider);
        }
        catch (Exception exception)
        {
            logger.LogInformation(exception, "Reading changed device {DeviceId} failed; the last known state stands", deviceId);
        }
    }

    private async Task ReadShownAsync(Guid deviceId, int epoch)
    {
        if (!IsShowing(deviceId, epoch))
        {
            return;
        }

        var ticket = ++lastTicket;
        TypedDeviceDetailResponse detail;
        try
        {
            detail = await apiClient.GetDeviceAsync(deviceId);
        }
        catch (ApiException exception) when (exception.IsDeviceNotFound)
        {
            await CloseRemovedAsync(deviceId, epoch);
            return;
        }

        if (!IsShowing(deviceId, epoch))
        {
            return;
        }

        if (IsUsingOfflineData || Device is null)
        {
            await LoadAsync(deviceId);
            return;
        }

        ApplyRereadSafely(deviceId, epoch, ticket, detail);
        await ApplyAreaLabelsAsync(deviceId, TryReadAreaLabelsAsync(detail, CancellationToken.None));
    }

    private async Task CloseRemovedAsync(Guid deviceId, int epoch)
    {
        if (!IsShowing(deviceId, epoch))
        {
            return;
        }

        Climate.Clear();
        Deactivate();
        lastLoadedDeviceId = null;
        notices?.Post(RemovedNotice);
        try
        {
            await navigator.GoBackAsync();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Closing the sheet of removed device {DeviceId} failed", deviceId);
        }
    }

    private void OnDeviceAvailabilityChanged(DeviceAvailabilityChangedEvent e)
    {
        if (e.DeviceId != currentDeviceId || Device is null)
        {
            return;
        }

        var back = DeviceSummaryPatch.BringsBackWithoutValues(Device.ActiveSourceId, e);
        availabilityTicket = ++lastTicket;
        Device = Device with
        {
            Availability = e.Availability,
            CapturedAtUtc = e.UpdatedAtUtc
        };
        if (!ReferenceEquals(capabilityDescriptor, DeviceReachability.ControllableDescriptor(Device)))
        {
            ApplyLiveDevice(Device);
            ApplyCapabilities(Device, onlyWhenChanged: true);
        }

        RefreshClimate();
        if (back)
        {
            ReadOldCopy(e.DeviceId);
        }
    }

    private void OnDeviceCommandStatusChanged(DeviceCommandStatusChangedEvent e)
    {
        if (e.DeviceId != currentDeviceId || Device is null)
        {
            return;
        }

        var list = Device.RecentCommands.ToList();
        var index = list.FindIndex(c => c.Id == e.CommandLogId);
        if (index >= 0)
        {
            list[index] = list[index] with
            {
                Status = e.Status,
                FailureReason = e.FailureReason,
                CompletedAtUtc = e.CompletedAtUtc
            };
            commandStatusTickets[e.CommandLogId] = ++lastTicket;
            Device = Device with { RecentCommands = list };
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (ResumeIfActed() is Guid deviceId)
        {
            await LoadAsync(deviceId);
        }
    }

    private async Task<bool> ExecuteCanonicalCommandAsync(DeviceCommand command, bool deferRefresh = false, bool rereadOnRefusal = false)
    {
        if (ResumeIfActed() is not Guid deviceId)
        {
            return false;
        }

        var accepted = false;

        IsSendingCommand = true;
        OnPropertyChanged(nameof(CanControl));
        StatusMessage = string.Empty;

        try
        {
            var response = await apiClient.SendCanonicalCommandAsync(deviceId, command);
            if (Device is not null)
            {
                var updatedCommands = Device.RecentCommands.Prepend(new DeviceCommandLogResponse(
                    response.CommandLogId,
                    response.CommandName,
                    response.Status,
                    JsonSerializer.Serialize(command, serializerOptions),
                    response.FailureReason,
                    response.CreatedAtUtc,
                    response.CompletedAtUtc)).ToArray();

                Device = Device with { RecentCommands = updatedCommands };
            }

            accepted = response.Status.Equals("Accepted", StringComparison.OrdinalIgnoreCase);
            StatusMessage = accepted
                ? "Command accepted by the backend."
                : $"Command status: {response.Status}.";

            if (!deferRefresh)
            {
                await RereadAfterCommandAsync(deviceId);
                rereadOnRefusal = false;
            }
        }
        catch (ApiException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }
        finally
        {
            IsSendingCommand = false;
            OnPropertyChanged(nameof(CanControl));
        }

        if (!accepted && rereadOnRefusal)
        {
            await TryRereadAsync(deviceId);
        }

        return accepted;
    }

    private async Task TryRereadAsync(Guid deviceId)
    {
        try
        {
            await RereadAfterCommandAsync(deviceId);
        }
        catch (Exception exception)
        {
            LogRefusedCommandRereadFailed(logger, exception, deviceId);
        }
    }

    private async Task RereadAfterCommandAsync(Guid deviceId)
    {
        var epoch = viewEpoch;
        var ticket = ++lastTicket;
        var detailTask = apiClient.GetDeviceAsync(deviceId);
        var historyTask = apiClient.GetDeviceHistoryAsync(deviceId, null);

        if (await TryReadAsync(detailTask) is { } detail)
        {
            ApplyRereadSafely(deviceId, epoch, ticket, detail);
        }

        if (await TryReadAsync(historyTask) is { } history && IsShowing(deviceId, epoch) && Device is not null)
        {
            try
            {
                ApplyTimeline(history);
                await offlineCacheStore.SaveDeviceAsync(new DeviceSnapshot(deviceId, Device, history, DateTimeOffset.UtcNow));
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Refreshing the timeline or offline copy of device {DeviceId} failed", deviceId);
            }
        }

        if (IsShowing(deviceId, epoch))
        {
            ScheduleSettleReread(deviceId, epoch);
        }
    }

    private async Task<IReadOnlyDictionary<string, string>?> TryReadAreaLabelsAsync(TypedDeviceDetailResponse detail, CancellationToken cancellationToken)
    {
        if (detail.AvailabilityDescriptor?.Capabilities.Any(capability => AreaNaming.IsAreaKey(capability.Key)) != true)
        {
            return null;
        }

        try
        {
            return (await apiClient.GetDeviceAreaLabelsAsync(detail.Id, cancellationToken)).Labels;
        }
        catch (Exception exception)
        {
            LogAreaLabelsUnreadable(logger, exception, detail.Id);
            return null;
        }
    }

    private async Task ApplyAreaLabelsAsync(Guid deviceId, Task<IReadOnlyDictionary<string, string>?>? read)
    {
        if (read is null || await read is not { } labels)
        {
            return;
        }

        fetchedAreaLabels = (deviceId, labels);
        RefreshVacuum();
        if (Device is { } shown && shown.Id == deviceId && currentDeviceId == deviceId && !TryApplyTypedControlsInPlace(shown))
        {
            ApplyTypedControls(shown);
        }
    }

    private AreaNaming AreaNamingFor(TypedDeviceDetailResponse detail)
        => AreaNaming.From(detail.AvailabilityDescriptor, fetchedAreaLabels is { } fetched && fetched.DeviceId == detail.Id ? fetched.Labels : null);

    private bool IsShowing(Guid deviceId, int epoch) => epoch == viewEpoch && deviceId == currentDeviceId;

    private async Task<T?> TryReadAsync<T>(Task<T> read) where T : class
    {
        try
        {
            return await read;
        }
        catch (Exception exception)
        {
            logger.LogInformation(exception, "A post-command read failed; the last known state stands");
            return null;
        }
    }

    private void ApplyRereadSafely(Guid deviceId, int epoch, long ticket, TypedDeviceDetailResponse detail)
    {
        try
        {
            ApplyReread(deviceId, epoch, ticket, detail);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Applying a post-command read of device {DeviceId} failed", deviceId);
        }
    }

    private void ApplyReread(Guid deviceId, int epoch, long ticket, TypedDeviceDetailResponse detail)
    {
        if (!IsShowing(deviceId, epoch) || Device is not { } current || ticket < rereadTicket)
        {
            return;
        }

        rereadTicket = ticket;
        var merged = MergeReread(current, detail, ticket);
        ApplyLiveDevice(merged);
        ApplyCapabilities(merged, onlyWhenChanged: true);
        OnPropertyChanged(nameof(CanControl));
    }

    private TypedDeviceDetailResponse MergeReread(TypedDeviceDetailResponse current, TypedDeviceDetailResponse read, long ticket)
    {
        var merged = read;
        if (stateTicket > ticket && (current.ActiveSourceId is null || read.ActiveSourceId == current.ActiveSourceId))
        {
            merged = merged with
            {
                State = current.State,
                CanonicalState = current.CanonicalState,
                CapturedAtUtc = current.CapturedAtUtc,
                LastSeenAtUtc = current.LastSeenAtUtc,
                Freshness = current.Freshness,
            };
        }
        else
        {
            stateTicket = ticket;
            listedSilent = read.Silent;
        }

        if (availabilityTicket > ticket)
        {
            merged = merged with { Availability = current.Availability };
        }
        else
        {
            availabilityTicket = ticket;
        }

        if (descriptorTicket > ticket)
        {
            merged = KeepDefinition(merged, current);
        }
        else
        {
            descriptorTicket = ticket;
        }

        if (roomTicket > ticket)
        {
            merged = KeepRoom(merged, current);
        }

        return merged with { RecentCommands = MergeCommandLog(current.RecentCommands, read.RecentCommands, ticket) };
    }

    private static TypedDeviceDetailResponse KeepDefinition(TypedDeviceDetailResponse read, TypedDeviceDetailResponse current) =>
        read with { DeviceType = current.DeviceType, AvailabilityDescriptor = current.AvailabilityDescriptor };

    private static TypedDeviceDetailResponse KeepRoom(TypedDeviceDetailResponse read, TypedDeviceDetailResponse current) =>
        read with { RoomId = current.RoomId, RoomName = current.RoomName };

    private IReadOnlyCollection<DeviceCommandLogResponse> MergeCommandLog(
        IReadOnlyCollection<DeviceCommandLogResponse> current,
        IReadOnlyCollection<DeviceCommandLogResponse> read,
        long ticket)
    {
        if (commandLogTicket > ticket)
        {
            return current;
        }

        commandLogTicket = ticket;
        var pushedSince = current
            .Where(entry => commandStatusTickets.GetValueOrDefault(entry.Id) > ticket)
            .ToDictionary(entry => entry.Id);
        return pushedSince.Count == 0
            ? read
            : read.Select(entry => pushedSince.GetValueOrDefault(entry.Id) ?? entry).ToArray();
    }

    private void ScheduleSettleReread(Guid deviceId, int epoch)
    {
        CancelSettleReread();
        ITimer? timer = null;
        timer = timeProvider.CreateTimer(
            _ => DispatchToMainThread(() => OnSettleRereadDue(timer!, deviceId, epoch)),
            null,
            CommandSettleDelay,
            Timeout.InfiniteTimeSpan);
        settleRereadTimer = timer;
    }

    private void CancelSettleReread()
    {
        settleRereadTimer?.Dispose();
        settleRereadTimer = null;
    }

    private async void OnSettleRereadDue(ITimer source, Guid deviceId, int epoch)
    {
        if (!ReferenceEquals(source, settleRereadTimer) || !IsShowing(deviceId, epoch))
        {
            return;
        }

        CancelSettleReread();
        var ticket = ++lastTicket;
        if (await TryReadAsync(apiClient.GetDeviceAsync(deviceId)) is { } detail)
        {
            ApplyRereadSafely(deviceId, epoch, ticket, detail);
        }
    }

    [RelayCommand]
    private Task GoBackAsync()
    {
        return navigator.GoBackAsync();
    }

    private void ApplyData(TypedDeviceDetailResponse detail, DeviceHistoryResponse history, long ticket)
    {
        if (Device is { } shown && shown.Id == detail.Id && descriptorTicket > ticket)
        {
            detail = KeepDefinition(detail, shown);
        }
        else
        {
            descriptorTicket = ticket;
        }

        if (Device is { } held && held.Id == detail.Id && roomTicket > ticket)
        {
            detail = KeepRoom(detail, held);
        }

        Device = detail;
        rereadTicket = Math.Max(rereadTicket, ticket);
        stateTicket = availabilityTicket = commandLogTicket = ticket;
        commandStatusTickets.Clear();
        ApplyState(detail.State);
        ApplyCapabilities(detail);
        if (!(rowsDeviceId == currentDeviceId && TryApplyTypedControlsInPlace(detail)))
        {
            ApplyTypedControls(detail);
        }

        ApplyPendingDeepLinkGang(detail);
        ApplyTimeline(history);
        var numericMetrics = history.Telemetry
            .Where(sample => sample.NumericValue is not null)
            .Select(sample => sample.MetricName)
            .ToList();
        ChartMetricName = numericMetrics
            .OrderBy(SensorReadingPriority.RankOf)
            .FirstOrDefault();
        HumidityMetricName = numericMetrics.FirstOrDefault(name => name.Contains("humidity", StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(CanControl));
    }

    private void ApplyPendingDeepLinkGang(TypedDeviceDetailResponse detail)
    {
        if (deviceSheetTarget is null)
        {
            return;
        }

        var pending = deviceSheetTarget.PendingChannelIndex;

        deviceSheetTarget.Clear();

        if (pending is not int index)
        {
            return;
        }

        var suffix = $"[{index}].isOn";
        var gangKey = ResolveControllableChannelGangs(detail)
            .FirstOrDefault(gang => gang.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .Key;

        if (gangKey is not null)
        {
            SelectedCapabilityKey = gangKey;
        }
    }

    private void ApplyTypedControls(TypedDeviceDetailResponse detail)
    {
        var held = rowsDeviceId == currentDeviceId ? ControlRows.ToArray() : [];
        rowsDeviceId = currentDeviceId;
        ControlRows.Clear();
        ReadingRows.Clear();

        var result = DeviceControlRowBuilder.Build(detail, detail.EffectiveAccess.CanControl, PressCanonicalValueAsync, AreaNamingFor(detail));
        foreach (var row in result.Controls)
        {
            held.FirstOrDefault(previous => previous.Key == row.Key)?.CarryInputTo(row);
            row.Edited = NoteEdit;

            ControlRows.Add(row);
        }

        foreach (var row in result.Readings)
        {
            ReadingRows.Add(row);
        }

        if (ShowConfirm && PendingConfirmKey is { } armed)
        {
            EndEdit(armed, begin: true);
        }

        RefreshTypedControlDerivedState();
        RebuildCameraGroups();

        if (!IsLevelDispatchInFlight())
        {
            SeedLevelFromVessel();
        }

        RebuildLevelStops();
    }

    private bool TryApplyTypedControlsInPlace(TypedDeviceDetailResponse detail)
    {
        var rebuilt = DeviceControlRowBuilder.Build(detail, detail.EffectiveAccess.CanControl, PressCanonicalValueAsync, AreaNamingFor(detail));
        if (!DeviceControlRowBuilder.IsSameSurface(ControlRows, rebuilt.Controls)
            || !DeviceControlRowBuilder.IsSameSurface(ReadingRows, rebuilt.Readings))
        {
            return false;
        }

        DeviceControlRowBuilder.ApplyState(ControlRows.Concat(ReadingRows), detail.CanonicalState, AreaNamingFor(detail));

        var wasCamera = SheetKind == DeviceSheetKind.Camera;
        RefreshTypedControlDerivedState();

        var isCamera = SheetKind == DeviceSheetKind.Camera;
        if (wasCamera != isCamera || (isCamera && CameraGroups.Count == 0))
        {
            RebuildCameraGroups();
        }

        return true;
    }

    private void RebuildCameraGroups()
    {
        var wasExpanded = cameraGroupsDeviceId == currentDeviceId
            ? CameraGroups.ToDictionary(group => group.Slug, group => group.IsExpanded, StringComparer.Ordinal)
            : [];

        ClearCameraGroups();
        if (SheetKind != DeviceSheetKind.Camera)
        {
            return;
        }

        var result = CameraCapabilityGroups.Build(
            ControlRows.Concat(ReadingRows),
            Device?.EffectiveAccess.CanControl == true,
            PressCanonicalValuesAsync,
            timeProvider,
            DispatchToMainThread,
            viewModeService.Current);
        cameraGroupsDeviceId = currentDeviceId;
        CameraStreamState = result.StreamState;
        foreach (var group in result.Groups)
        {
            if (wasExpanded.TryGetValue(group.Slug, out var expanded))
            {
                group.IsExpanded = expanded;
            }

            CameraGroups.Add(group);
        }
    }

    private void ClearCameraGroups()
    {
        foreach (var group in CameraGroups)
        {
            group.Detach();
        }

        CameraGroups.Clear();
        CameraStreamState = null;
        cameraGroupsDeviceId = null;
    }

    private Guid? cameraGroupsDeviceId;

    private void RefreshTypedControlDerivedState()
    {
        HasControlRows = ControlRows.Count > 0;
        HasReadingRows = ReadingRows.Count > 0;
        HasTypedControls = HasControlRows || HasReadingRows;
        SheetKind = ResolveSheetKind();
        RefreshClimate();
        var embedUrl = SheetKind == DeviceSheetKind.Camera && currentDeviceId is { } cameraId
            ? CameraEmbed.BuildUrl(sessionManager?.BaseUrl, cameraId)
            : null;
        var privacy = SheetKind == DeviceSheetKind.Camera ? CameraPrivacyRule.Of(Device?.CanonicalState) : CameraPrivacy.None;
        CameraEmbedUrl = privacy == CameraPrivacy.LivestreamPrivate ? null : embedUrl;
        if (SheetKind == DeviceSheetKind.Camera && currentDeviceId is { } pictureId)
        {
            Picture.Begin(pictureId, !string.IsNullOrEmpty(embedUrl), privacy);
        }
        else
        {
            Picture.Stop();
        }

        vesselIsCritical = VesselRow is { } vessel && IsCapabilityCritical(vessel.Key);
    }

    private DeviceSheetKind ResolveSheetKind()
    {
        if (capabilityDescriptor?.DeviceType == DeviceType.Camera)
        {
            return DeviceSheetKind.Camera;
        }

        if (ClimateSheetProjection.Applies(capabilityDescriptor))
        {
            return FullControlsInEffect ? DeviceSheetKind.Control : DeviceSheetKind.Climate;
        }

        if (capabilityDescriptor?.DeviceType == DeviceType.Vacuum)
        {
            return DeviceSheetKind.Vacuum;
        }

        if (ControlRows.OfType<ChannelControlRow>().Any())
        {
            return DeviceSheetKind.Outlet;
        }

        return HasControlRows ? DeviceSheetKind.Control : DeviceSheetKind.Reading;
    }

    private bool FullControlsInEffect => fullControlsDevice is Guid id && id == currentDeviceId && HasControlRows
        && ClimateSheetProjection.Applies(capabilityDescriptor);

    private Guid? fullControlsDevice;

    public bool IsFullControlsOpen => SheetKind == DeviceSheetKind.Control && FullControlsInEffect;

    [RelayCommand]
    private void OpenFullControls()
    {
        if (SheetKind == DeviceSheetKind.Climate && Climate.OffersFullControls && currentDeviceId is Guid deviceId)
        {
            SwitchFullControls(deviceId);
        }
    }

    [RelayCommand]
    private void CloseFullControls()
    {
        if (IsFullControlsOpen)
        {
            SwitchFullControls(null);
        }
    }

    private void SwitchFullControls(Guid? deviceId)
    {
        fullControlsDevice = deviceId;
        RefreshTypedControlDerivedState();
        OnPropertyChanged(nameof(IsFullControlsOpen));
    }

    private void RefreshClimate()
    {
        if (SheetKind == DeviceSheetKind.Climate && Device is { } detail && Header is { } header)
        {
            Climate.Apply(ClimateSheetProjection.From(detail, ControlRows, header, viewModeService.Current), detail.Id, detail.FriendlyName);
        }
        else
        {
            Climate.Clear();
        }
    }

    private void PostBackgroundNotice(string message)
    {
        if (notices is not null)
        {
            notices.Post(message);
        }
        else
        {
            StatusMessage = message;
        }
    }

    private async Task<ClimateSendResult> SendClimateAsync(Guid deviceId, DeviceCommandValue value)
    {
        try
        {
            var response = await apiClient.SendCanonicalCommandAsync(deviceId, DeviceCommand.Single(DeviceType.Climate, value));
            if (!response.Status.Equals("Accepted", StringComparison.OrdinalIgnoreCase))
            {
                return new ClimateSendResult(false);
            }

            _ = RereadClimateAsync(deviceId);
            return new ClimateSendResult(true);
        }
        catch (Exception)
        {
            return new ClimateSendResult(false);
        }
    }

    private async Task RereadClimateAsync(Guid deviceId)
    {
        try
        {
            await RereadAfterCommandAsync(deviceId);
        }
        catch (Exception exception)
        {
            LogClimateRereadFailed(logger, exception, deviceId);
        }
    }

    private Task PressCanonicalValueAsync(DeviceCommandValue value) => PressCapabilityAsync(value.Key, value);

    private Task PressCanonicalValuesAsync(IReadOnlyList<DeviceCommandValue> values)
        => PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, values);

    private Task SendCanonicalValueAsync(DeviceCommandValue value, bool deferRefresh = false)
    {
        if (capabilityDescriptor is null || Device?.EffectiveAccess.CanControl != true || ResumeIfActed() is null)
        {
            return Task.CompletedTask;
        }

        return ExecuteCanonicalCommandAsync(DeviceCommand.Single(capabilityDescriptor.DeviceType, value), deferRefresh);
    }

    private Task SendCanonicalValuesAsync(IReadOnlyList<DeviceCommandValue> values, bool deferRefresh = false)
    {
        if (capabilityDescriptor is null || Device?.EffectiveAccess.CanControl != true || ResumeIfActed() is null || values.Count == 0)
        {
            return Task.CompletedTask;
        }

        return ExecuteCanonicalCommandAsync(new DeviceCommand(capabilityDescriptor.DeviceType, values), deferRefresh);
    }

    private void ApplyState(JsonElement? state)
    {
        StateEntries.Clear();

        if (state is null || state.Value.ValueKind == JsonValueKind.Null)
        {
            StateEntries.Add(new DeviceStateEntry("state", "No state reported yet"));
            return;
        }

        var element = state.Value;
        if (element.ValueKind != JsonValueKind.Object)
        {
            StateEntries.Add(new DeviceStateEntry("state", FormatValue(element)));
            return;
        }

        foreach (var property in element.EnumerateObject().OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            StateEntries.Add(new DeviceStateEntry(property.Name, FormatValue(property.Value)));
        }
    }

    private void ApplyCapabilities(TypedDeviceDetailResponse detail, bool onlyWhenChanged = false)
    {
        capabilityDescriptor = DeviceReachability.ControllableDescriptor(detail);

        var controllable = capabilityDescriptor?.Capabilities
            .Where(item => item.Controllable && IsCommandableKind(item.Kind))
            .OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        var options = controllable.Select(capability => new SelectableOption(capability.Key, capability.Label)).ToList();

        var channelGangs = ResolveControllableChannelGangs(detail);
        options.AddRange(channelGangs.Select(gang => new SelectableOption(gang.Key, gang.Label)));

        if (onlyWhenChanged && CapabilityOptions.SequenceEqual(options))
        {
            return;
        }

        CapabilityOptions.Clear();
        foreach (var option in options)
        {
            CapabilityOptions.Add(option);
        }

        if (CapabilityOptions.Count > 0 &&
            (SelectedCapabilityKey is null || CapabilityOptions.All(option => !string.Equals(option.Value, SelectedCapabilityKey, StringComparison.OrdinalIgnoreCase))))
        {
            SelectedCapabilityKey = CapabilityOptions[0].Value;
        }
    }

    private static List<(string Key, string Label)> ResolveControllableChannelGangs(TypedDeviceDetailResponse detail)
    {
        var gangs = new List<(string Key, string Label)>();
        var channelEntries = DeviceReachability.ControllableDescriptor(detail)?.Capabilities
            .Where(item => item.Controllable && item.Kind == CapabilityKind.Channel)
            ?? [];

        foreach (var entry in channelEntries)
        {
            var channels = CanonicalChannels.GetGangs(entry, detail.CanonicalState);
            var names = ChannelNaming.Resolve(channels.Select(channel => (string?)channel.Label).ToArray());
            for (var position = 0; position < channels.Count; position++)
            {
                var channel = channels[position];
                if (ChannelCommandability.IsCommandableChannel(detail.EffectiveAccess.CanControl, channel.Controllable))
                {
                    gangs.Add(($"{entry.Key}[{channel.Index}].isOn", names[position].Text));
                }
            }
        }

        return gangs;
    }

    private void ApplyTimeline(DeviceHistoryResponse history)
    {
        TimelineEntries.Clear();

        foreach (var telemetry in history.Telemetry.OrderByDescending(item => item.RecordedAtUtc).Take(12))
        {
            TimelineEntries.Add(new TimelineEntry(
                telemetry.MetricName,
                BuildTelemetryValue(telemetry),
                telemetry.RecordedAtUtc,
                "telemetry"));
        }

        foreach (var stateEvent in history.StateEvents.OrderByDescending(item => item.OccurredAtUtc).Take(12))
        {
            TimelineEntries.Add(new TimelineEntry(
                stateEvent.StateProperty,
                $"{stateEvent.PreviousValue ?? "∅"} → {stateEvent.NewValue ?? "∅"}",
                stateEvent.OccurredAtUtc,
                "state"));
        }

        var ordered = TimelineEntries.OrderByDescending(item => item.TimestampUtc).ToArray();
        TimelineEntries.Clear();
        foreach (var item in ordered)
        {
            TimelineEntries.Add(item);
        }
    }

    private static string BuildTelemetryValue(DeviceTelemetrySampleResponse telemetry)
    {
        if (telemetry.NumericValue is double numericValue)
        {
            return telemetry.Unit is null
                ? numericValue.ToString("0.##", CultureInfo.InvariantCulture)
                : $"{numericValue.ToString("0.##", CultureInfo.InvariantCulture)} {telemetry.Unit}";
        }

        if (telemetry.BoolValue is bool boolValue)
        {
            return boolValue ? "True" : "False";
        }

        return telemetry.TextValue ?? "n/a";
    }

    private static string FormatValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => value.GetRawText()
        };
    }

    [GeneratedRegex(@"^(?<root>.+)\[(?<index>\d+)\]\.isOn$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelGangKeyPattern { get; }

    private static bool IsCommandableKind(CapabilityKind kind) =>
        kind is CapabilityKind.Toggle or CapabilityKind.Number or CapabilityKind.Enum or CapabilityKind.Text;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullControlsOpen), nameof(ShowsSharedHeader))]
    public partial DeviceSheetKind SheetKind { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFullScreenCamera))]
    public partial string? CameraEmbedUrl { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotCameraFullScreen), nameof(ShowsSharedHeader))]
    [NotifyPropertyChangedFor(nameof(CameraFullScreenLabel))]
    public partial bool IsCameraFullScreen { get; set; }

    public bool IsNotCameraFullScreen => !IsCameraFullScreen;

    public bool ShowsSharedHeader => !IsCameraFullScreen && SheetKind != DeviceSheetKind.Camera;

    public CameraPictureViewModel Picture { get; }

    public bool CanFullScreenCamera => !string.IsNullOrEmpty(CameraEmbedUrl);

    public string CameraFullScreenLabel => IsCameraFullScreen ? BabyMonitorCopy.ExitFullScreen : BabyMonitorCopy.EnterFullScreen;

    partial void OnCameraEmbedUrlChanged(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            IsCameraFullScreen = false;
        }
    }

    [RelayCommand]
    private void ToggleCameraFullScreen()
    {
        if (CanFullScreenCamera)
        {
            IsCameraFullScreen = !IsCameraFullScreen;
        }
    }

    public void ExitCameraFullScreen() => IsCameraFullScreen = false;

    [ObservableProperty]
    public partial double Level { get; set; }

    public IReadOnlyList<LevelStop> LevelStops { get; private set; } = LevelStop.For(null);

    private void RebuildLevelStops()
    {
        LevelStops = LevelStop.For(VesselRow);
        OnPropertyChanged(nameof(LevelStops));
    }

    private NumberControlRow? VesselRow => VesselCaption.VesselRowOf(ControlRows);

    private void SeedLevelFromVessel()
    {
        if (VesselRow is not { } row)
        {
            return;
        }

        var range = row.Maximum - row.Minimum;
        Level = range > 0 ? Math.Clamp((row.Value - row.Minimum) / range, 0, 1) : 0;
    }

    private bool IsLevelDispatchInFlight() =>
        lastLevelDispatchUtc is { } last && timeProvider.GetUtcNow() - last < LevelThrottleInterval;

    [RelayCommand]
    private Task SetLevelStepAsync(LevelStop stop)
    {
        var fraction = Math.Clamp(stop.Fraction, 0, 1);
        lastLevelDispatchUtc = timeProvider.GetUtcNow();

        if (!vesselIsCritical)
        {
            Level = fraction;
        }

        return DispatchLevelAsync(fraction, guarded: true);
    }

    public Task StepLevelByAsync(double delta)
    {
        if (VesselRow is not { IsControllable: true } row || row.Maximum - row.Minimum <= 0)
        {
            return Task.CompletedTask;
        }

        var span = row.Maximum - row.Minimum;
        var current = vesselIsCritical ? row.Value : row.Minimum + (Math.Clamp(Level, 0d, 1d) * span);
        var next = DialGeometry.Snap(current + delta, row.Minimum, row.Maximum);
        return SetLevelStepAsync(new LevelStop(DialGeometry.Fraction(next, row.Minimum, row.Maximum), string.Empty));
    }

    public ControlSheetRows SheetRows => ControlSheetRows.From(ControlRows, ReadingRows.Where(IsListedOnControlSheet));

    private static bool IsListedOnControlSheet(DeviceControlRow row)
        => ChannelMemberKeys.IsMember(row.Key) || row.Key.StartsWith("evcharger.", StringComparison.Ordinal);

    public Task PressToggleAsync(ToggleControlRow row)
        => row.IsControllable ? PressCapabilityAsync(row.Key, DeviceCommandValue.Toggle(row.Key, !row.IsOn)) : Task.CompletedTask;

    public Task PressEnumOptionAsync(EnumControlRow row, string token)
        => row.IsControllable
            ? PressCapabilityAsync(
                row.Key,
                row.Kind == CapabilityKind.OpenEnum
                    ? DeviceCommandValue.OpenEnum(row.Key, token)
                    : DeviceCommandValue.Enum(row.Key, token))
            : Task.CompletedTask;

    public Task StepNumberAsync(NumberControlRow row, int direction)
    {
        if (NumberStepper.Target(row, direction) is not double target)
        {
            return Task.CompletedTask;
        }

        if (!IsCapabilityCritical(row.Key))
        {
            row.Value = target;
        }

        return PressCapabilityAsync(row.Key, DeviceCommandValue.Number(row.Key, target));
    }

    [RelayCommand]
    private Task SetLevelContinuousAsync(double fraction)
    {
        Level = Math.Clamp(fraction, 0, 1);

        var now = timeProvider.GetUtcNow();

        if (vesselIsCritical)
        {
            lastLevelDispatchUtc = now;
            return Task.CompletedTask;
        }

        if (lastLevelDispatchUtc is { } last && now - last < LevelThrottleInterval)
        {
            return Task.CompletedTask;
        }

        lastLevelDispatchUtc = now;
        return DispatchLevelAsync(Level, guarded: false);
    }

    [RelayCommand]
    private Task CommitLevelAsync()
    {
        lastLevelDispatchUtc = timeProvider.GetUtcNow();
        return DispatchLevelAsync(Level, guarded: true);
    }

    private Task DispatchLevelAsync(double fraction, bool guarded)
    {
        if (VesselRow is not { } row)
        {
            return Task.CompletedTask;
        }

        var clamped = Math.Clamp(fraction, 0, 1);
        var value = row.Minimum + (clamped * (row.Maximum - row.Minimum));
        var command = DeviceCommandValue.Number(row.Key, value);
        if (guarded && vesselIsCritical && MatchesReport(command))
        {
            if (IsArmedFor(row.Key))
            {
                Withdraw();
            }

            return Task.CompletedTask;
        }

        return guarded ? PressCanonicalValueAsync(command) : SendCanonicalValueAsync(command);
    }

    [ObservableProperty]
    public partial bool ShowConfirm { get; set; }

    [ObservableProperty]
    public partial string? PendingConfirmKey { get; set; }

    private string? pendingConfirmIdentity;

    private void SetPendingIdentity(string? identity) => pendingConfirmIdentity = identity;

    internal static string ConfirmIdentity(DeviceCommandValue value) => $"{value.Key}={CanonicalText(value)}";

    private static string CanonicalText(DeviceCommandValue value) => value.Kind switch
    {
        CapabilityKind.Toggle => value.BoolValue == true ? "true" : "false",
        CapabilityKind.Number => (value.NumberValue ?? double.NaN).ToString("R", CultureInfo.InvariantCulture),
        CapabilityKind.Enum => value.TokenValue ?? string.Empty,
        CapabilityKind.OpenEnum or CapabilityKind.Text => value.TextValue ?? string.Empty,
        CapabilityKind.TokenSet => string.Join(',', value.TokensValue ?? []),
        CapabilityKind.Color => ColorText(value.ColorValue),
        _ => string.Empty,
    };

    private static string ColorText(ColorValue? color) => color is null
        ? string.Empty
        : string.Join(
            ',',
            color.Red,
            color.Green,
            color.Blue,
            color.Model,
            color.Hue?.ToString("R", CultureInfo.InvariantCulture),
            color.Saturation?.ToString("R", CultureInfo.InvariantCulture),
            color.X?.ToString("R", CultureInfo.InvariantCulture),
            color.Y?.ToString("R", CultureInfo.InvariantCulture),
            color.White,
            color.WarmWhite,
            color.ColdWhite);

    private static string BatchIdentity(string identityKey, IReadOnlyList<DeviceCommandValue> values)
        => $"{identityKey}=[{string.Join(';', values.Select(ConfirmIdentity))}]";

    public bool IsArmedFor(string capabilityKey)
        => ShowConfirm && string.Equals(PendingConfirmKey, capabilityKey, StringComparison.OrdinalIgnoreCase);

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    [ObservableProperty]
    public partial string PendingConfirmText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? PendingConfirmSwatch { get; set; }

    public bool HasPendingConfirmSwatch => PendingConfirmSwatch is not null;

    partial void OnPendingConfirmSwatchChanged(string? value) => OnPropertyChanged(nameof(HasPendingConfirmSwatch));

    private DeviceControlRow? RowOf(string key)
        => ControlRows.Concat(ReadingRows)
            .Concat(ControlRows.OfType<ChannelControlRow>().SelectMany(row => row.Gangs))
            .Concat(CameraGroups.SelectMany(group => group.Rows))
            .FirstOrDefault(row => string.Equals(row.Key, key, StringComparison.OrdinalIgnoreCase));

    private CapabilityAvailability? DeclaredOf(string key)
        => capabilityDescriptor?.Capabilities.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));

    private string LabelOf(string key) => RowOf(key)?.Label ?? DeclaredOf(key)?.Label ?? key;

    private string? UnitOf(string key) => (RowOf(key) as NumberControlRow)?.Unit ?? DeclaredOf(key)?.Unit;

    private void RefreshPendingText()
    {
        if (!ShowConfirm || PendingConfirmKey is not { } key)
        {
            PendingConfirmText = string.Empty;
            PendingConfirmSwatch = null;
            return;
        }

        if (pendingConfirmValues is { } batch)
        {
            PendingConfirmText = ConfirmCopy.Text(batch.Select(value => (LabelOf(value.Key), value, UnitOf(value.Key))));
            PendingConfirmSwatch = null;
            return;
        }

        if (pendingConfirmValue is not { } armed)
        {
            return;
        }

        PendingConfirmText = string.Equals(key, VacuumSheet.CommandKey, StringComparison.OrdinalIgnoreCase)
            ? VacuumCopy.ConfirmText(pendingConfirmIdentity)
            : ConfirmCopy.Text(LabelOf(key), armed, UnitOf(key));
        PendingConfirmSwatch = ConfirmCopy.Swatch(armed);
    }

    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatusMessage));

    private DeviceCommandValue? pendingConfirmValue;

    private IReadOnlyList<DeviceCommandValue>? pendingConfirmValues;

    [RelayCommand]
    public Task ConfirmPendingAsync()
    {
        if (PendingConfirmKey is not { } armed)
        {
            return Task.CompletedTask;
        }

        if (pendingConfirmValues is { } batch)
        {
            return PressCapabilityBatchAsync(armed, batch);
        }

        return pendingConfirmValue is { } captured ? PressCapabilityAsync(captured.Key, captured) : Task.CompletedTask;
    }

    public async Task PressCapabilityAsync(string capabilityKey, DeviceCommandValue value)
    {
        if (Device?.EffectiveAccess.CanControl != true)
        {
            return;
        }

        if (WaterHeaterBoost.StartsBoost(value))
        {
            var entered = (RowOf(WaterHeaterBoost.DurationKey) as NumberControlRow)?.Draft;
            if (!WaterHeaterBoost.TryPair(value, entered, DeclaredOf(WaterHeaterBoost.DurationKey), out var boostWithDuration))
            {
                StatusMessage = "Enter a boost duration within the allowed range first.";
                return;
            }

            await PressCapabilityBatchAsync(capabilityKey, boostWithDuration);
            return;
        }

        var identity = ConfirmIdentity(value);
        var critical = IsCapabilityCritical(capabilityKey);
        if (critical && IsArmedFor(capabilityKey) && identity != pendingConfirmIdentity && MatchesReport(value))
        {
            Withdraw();
            return;
        }

        var action = criticalConfirmation.Press(critical, identity, MonotonicNow());
        if (action == ConfirmationAction.ShowConfirm)
        {
            Arm(capabilityKey, identity, value);
            return;
        }

        var confirmsOwnArming = pendingConfirmIdentity == identity && pendingConfirmValue is not null;
        var dispatchValue = confirmsOwnArming ? pendingConfirmValue! : value;
        RevertOtherThan(capabilityKey);
        Disarm();
        EndEdit(dispatchValue.Key);
        await SendCanonicalValueAsync(dispatchValue);
    }

    public void NoteEdit(DeviceCommandValue value)
    {
        if (Device?.EffectiveAccess.CanControl != true
            || !IsArmedFor(value.Key)
            || !IsCapabilityCritical(value.Key))
        {
            return;
        }

        if (ConfirmIdentity(value) == pendingConfirmIdentity)
        {
            return;
        }

        if (MatchesReport(value))
        {
            Withdraw();
            return;
        }

        criticalConfirmation.Reset();
        Disarm();
    }

    public async Task PressCapabilityBatchAsync(string identityKey, IReadOnlyList<DeviceCommandValue> values)
    {
        if (values.Count == 0 || Device?.EffectiveAccess.CanControl != true)
        {
            return;
        }

        if (!values.Any(value => IsCapabilityCritical(value.Key)))
        {
            await SendCanonicalValuesAsync(values);
            return;
        }

        var identity = BatchIdentity(identityKey, values);
        var action = criticalConfirmation.Press(true, identity, MonotonicNow());
        if (action == ConfirmationAction.ShowConfirm)
        {
            RevertOtherThan(identityKey);
            ShowConfirm = true;
            PendingConfirmKey = identityKey;
            SetPendingIdentity(identity);
            pendingConfirmValues = values;
            pendingConfirmValue = null;
            RefreshPendingText();
            ArmConfirmExpiry();
            return;
        }

        var confirmsOwnArming = pendingConfirmIdentity == identity && pendingConfirmValues is not null;
        var dispatch = confirmsOwnArming ? pendingConfirmValues! : values;
        RevertOtherThan(identityKey);
        Disarm();
        await SendCanonicalValuesAsync(dispatch);
    }

    private void Arm(string capabilityKey, string identity, DeviceCommandValue value)
    {
        RevertOtherThan(capabilityKey);
        foreach (var colour in RowsFor(capabilityKey).OfType<ColorControlRow>())
        {
            colour.BeginEdit();
        }

        ShowConfirm = true;
        pendingConfirmValue = value;
        pendingConfirmValues = null;
        PendingConfirmKey = capabilityKey;
        SetPendingIdentity(identity);
        RefreshPendingText();
        ArmConfirmExpiry();
    }

    private void Withdraw()
    {
        var armed = PendingConfirmKey;
        criticalConfirmation.Reset();
        Disarm();
        if (armed is not null)
        {
            RevertUnsent(armed);
        }
    }

    private bool MatchesReport(DeviceCommandValue value)
    {
        if (Device?.CanonicalState is not { } state || !state.TryGetValue(value.Key, out var reported) || reported is null)
        {
            return false;
        }

        return value.Kind switch
        {
            CapabilityKind.Toggle => reported.Toggle is bool on && on == value.BoolValue,
            CapabilityKind.Number => reported.Number is double number && value.NumberValue is double asked && Math.Abs(number - asked) <= 1e-6,
            CapabilityKind.Enum => string.Equals(reported.Text, value.TokenValue, StringComparison.OrdinalIgnoreCase),
            CapabilityKind.OpenEnum or CapabilityKind.Text => string.Equals(reported.Text, value.TextValue, StringComparison.Ordinal),
            CapabilityKind.Color => reported.Color is { } have && value.ColorValue is { } want
                && Math.Abs(have.Red - want.Red) <= 1 && Math.Abs(have.Green - want.Green) <= 1 && Math.Abs(have.Blue - want.Blue) <= 1,
            _ => false,
        };
    }

    private void Disarm()
    {
        CancelConfirmExpiry();
        ShowConfirm = false;
        PendingConfirmKey = null;
        SetPendingIdentity(null);
        pendingConfirmValue = null;
        pendingConfirmValues = null;
        RefreshPendingText();
    }

    private void RevertOtherThan(string capabilityKey)
    {
        if (PendingConfirmKey is { } previous && !string.Equals(previous, capabilityKey, StringComparison.OrdinalIgnoreCase))
        {
            RevertUnsent(previous);
        }
    }

    private void RevertUnsent(string capabilityKey)
    {
        if (Device is not { } detail)
        {
            return;
        }

        var rows = RowsFor(capabilityKey).ToArray();
        foreach (var colour in rows.OfType<ColorControlRow>())
        {
            colour.EndEdit();
        }

        DeviceControlRowBuilder.ApplyState(rows, detail.CanonicalState, AreaNamingFor(detail));
        foreach (var number in rows.OfType<NumberControlRow>())
        {
            number.ResetDraft();
        }

        if (VesselRow is { } vessel && string.Equals(vessel.Key, capabilityKey, StringComparison.OrdinalIgnoreCase))
        {
            SeedLevelFromVessel();
        }
    }

    private void EndEdit(string capabilityKey, bool begin = false)
    {
        foreach (var colour in RowsFor(capabilityKey).OfType<ColorControlRow>())
        {
            if (begin)
            {
                colour.BeginEdit();
            }
            else
            {
                colour.EndEdit();
            }
        }
    }

    private IEnumerable<DeviceControlRow> RowsFor(string capabilityKey)
        => ControlRows
            .Concat(ControlRows.OfType<ChannelControlRow>().SelectMany(channel => channel.Gangs))
            .Where(row => string.Equals(row.Key, capabilityKey, StringComparison.OrdinalIgnoreCase));

    public void ResetConfirm() => Withdraw();

    private void ArmConfirmExpiry()
    {
        CancelConfirmExpiry();
        ITimer? timer = null;
        timer = timeProvider.CreateTimer(
            _ => DispatchToMainThread(() => OnConfirmWindowLapsed(timer!)),
            null,
            criticalConfirmation.ConfirmWindow,
            Timeout.InfiniteTimeSpan);
        confirmExpiryTimer = timer;
    }

    private void DispatchToMainThread(Action action)
    {
        if (mainThreadDispatcher is null)
        {
            action();
        }
        else
        {
            mainThreadDispatcher.Post(action);
        }
    }

    private void CancelConfirmExpiry()
    {
        confirmExpiryTimer?.Dispose();
        confirmExpiryTimer = null;
    }

    private void OnConfirmWindowLapsed(ITimer source)
    {
        if (!ReferenceEquals(source, confirmExpiryTimer))
        {
            return;
        }

        var armed = PendingConfirmKey;
        criticalConfirmation.Reset();
        Disarm();
        if (armed is not null)
        {
            RevertUnsent(armed);
        }
    }

    private bool IsCapabilityCritical(string capabilityKey)
    {
        if (capabilityDescriptor is null)
        {
            return true;
        }

        if (capabilityDescriptor.Capabilities.Any(capability =>
                capability.IsCritical &&
                capability.Key.Equals(capabilityKey, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var match = ChannelGangKeyPattern.Match(capabilityKey);
        return match.Success && capabilityDescriptor.Capabilities.Any(capability =>
            capability.IsCritical &&
            capability.Kind == CapabilityKind.Channel &&
            capability.Key.Equals(match.Groups["root"].Value, StringComparison.OrdinalIgnoreCase));
    }

    private TimeSpan MonotonicNow() => timeProvider.GetUtcNow() - confirmAnchorUtc;

    [ObservableProperty]
    public partial HistorySegment SelectedSegment { get; set; } = HistorySegment.Last24Hours;

    [ObservableProperty]
    public partial HistoryChartSeries ChartSeries { get; set; } = HistoryChartSeries.Empty;

    public HistoryChartAxis ChartAxis { get; private set; } = HistoryChartAxis.Empty;

    [ObservableProperty]
    public partial ChartReadout? ChartReadout { get; set; }

    partial void OnChartSeriesChanged(HistoryChartSeries value)
    {
        ChartAxis = HistoryChartAxis.For(value);
        OnPropertyChanged(nameof(ChartAxis));

        ChartReadout = null;
    }

    public void ScrubChart(double fraction) => ChartReadout = ChartAxis.At(fraction);

    public void ClearChartScrub() => ChartReadout = null;

    [ObservableProperty]
    public partial string? ChartMetricName { get; set; }

    [ObservableProperty]
    public partial HistoryChartSeries HumidityChartSeries { get; set; } = HistoryChartSeries.Empty;

    [ObservableProperty]
    public partial bool HasHumiditySeries { get; set; }

    public string? HumidityMetricName { get; private set; }

    private const int HistorySampleLimit = 500;

    [RelayCommand]
    private async Task SelectSegmentAsync(HistorySegment segment)
    {
        SelectedSegment = segment;
        await RefreshChartSeriesAsync(CancellationToken.None);
    }

    private async Task RefreshChartSeriesAsync(CancellationToken cancellationToken)
    {
        await RefreshMainChartSeriesAsync(cancellationToken);
        await RefreshHumiditySeriesAsync(cancellationToken);
    }

    private async Task RefreshMainChartSeriesAsync(CancellationToken cancellationToken)
    {
        if (currentDeviceId is not Guid deviceId || string.IsNullOrWhiteSpace(ChartMetricName))
        {
            return;
        }

        var metric = ChartMetricName;
        var now = timeProvider.GetUtcNow();

        try
        {
            if (SelectedSegment == HistorySegment.Last7Days)
            {
                var response = await apiClient.GetChartSeriesAsync(deviceId, metric, now - TimeSpan.FromDays(7), now, cancellationToken);
                var series = response.Series.FirstOrDefault(item => item.MetricName.Equals(metric, StringComparison.OrdinalIgnoreCase))
                    ?? response.Series.FirstOrDefault();
                ChartSeries = series is null ? HistoryChartSeries.Empty : HistoryChartSeries.FromChart(series);
            }
            else
            {
                var history = await apiClient.GetDeviceHistoryAsync(
                    deviceId, metric, fromUtc: now - TimeSpan.FromHours(24), toUtc: now, limit: HistorySampleLimit, cancellationToken: cancellationToken);
                ChartSeries = HistoryChartSeries.FromTelemetry(history.Telemetry, metric);
            }
        }
        catch
        {
        }
    }

    private async Task RefreshHumiditySeriesAsync(CancellationToken cancellationToken)
    {
        if (currentDeviceId is not Guid deviceId || string.IsNullOrWhiteSpace(HumidityMetricName))
        {
            HumidityChartSeries = HistoryChartSeries.Empty;
            HasHumiditySeries = false;
            return;
        }

        var metric = HumidityMetricName;
        var now = timeProvider.GetUtcNow();

        try
        {
            var history = await apiClient.GetDeviceHistoryAsync(
                deviceId, metric, fromUtc: now - TimeSpan.FromHours(24), toUtc: now, limit: HistorySampleLimit, cancellationToken: cancellationToken);
            var series = HistoryChartSeries.FromTelemetry(history.Telemetry, metric);
            HumidityChartSeries = series;
            HasHumiditySeries = series.Points.Count > 0;
        }
        catch
        {
            HumidityChartSeries = HistoryChartSeries.Empty;
            HasHumiditySeries = false;
        }
    }

    [ObservableProperty]
    public partial bool IsFavourite { get; set; }

    private async Task SeedFavouriteAsync(Guid deviceId)
    {
        if (favourites is null)
        {
            return;
        }

        try
        {
            var ids = await favourites.GetAsync();
            IsFavourite = ids.Contains(deviceId);
        }
        catch
        {
        }
    }

    [RelayCommand]
    private Task AddFavouriteAsync() => ChangeFavouriteAsync(static (service, deviceId) => service.AddAsync(deviceId));

    [RelayCommand]
    private Task RemoveFavouriteAsync() => ChangeFavouriteAsync(static (service, deviceId) => service.RemoveAsync(deviceId));

    private async Task ChangeFavouriteAsync(Func<IFavouritesService, Guid, Task<FavouriteWriteResult>> change)
    {
        if (favourites is null || currentDeviceId is not Guid deviceId)
        {
            return;
        }

        try
        {
            var result = await change(favourites, deviceId);
            IsFavourite = result.Favourites.Contains(deviceId);
        }
        catch (Exception exception)
        {
            PostBackgroundNotice(DescribeFavouriteFailure(exception));
        }
    }

    private static string DescribeFavouriteFailure(Exception exception) => exception switch
    {
        ApiException refused => refused.Message,
        HttpRequestException or OperationCanceledException => "The request did not get through. Try again.",
        _ => "Could not change favourites.",
    };

    [RelayCommand]
    private Task ToggleFavouriteAsync() => IsFavourite ? RemoveFavouriteAsync() : AddFavouriteAsync();

    [RelayCommand]
    private async Task OpenRoomAsync()
    {
        if (Device?.RoomId is not Guid roomId)
        {
            return;
        }

        await navigator.GoBackAsync();
        await navigator.GoToDevicesAsync(roomId);
    }

    public IReadOnlyList<ToggleControlRow> TurnAllOffGangs
    {
        get
        {
            var canControl = Device?.EffectiveAccess.CanControl == true;
            return ControlRows.OfType<ChannelControlRow>().FirstOrDefault()?.Gangs
                .Where(gang => gang.IsOn && ChannelCommandability.IsCommandableChannel(canControl, gang.IsControllable) && !IsCapabilityCritical(gang.Key))
                .ToArray() ?? [];
        }
    }

    public string TurnAllOffText => ChannelSheetCopy.TurnOffText(TurnAllOffGangs.Count);

    public bool HasTurnAllOff => TurnAllOffGangs.Count > 0;

    [RelayCommand]
    private async Task TurnAllOffAsync()
    {
        var plan = TurnAllOffGangs;
        if (plan.Count == 0)
        {
            return;
        }

        var buttonText = ChannelSheetCopy.TurnOffText(plan.Count);
        var toggled = 0;
        foreach (var gang in plan)
        {
            await SendCanonicalValueAsync(DeviceCommandValue.Toggle(gang.Key, false), deferRefresh: true);
            toggled++;
        }

        if (toggled > 0 && currentDeviceId is Guid deviceId && Device is not null)
        {
            await RereadAfterCommandAsync(deviceId);
        }

        changeStrip?.Show(ChangeStrip.FromMultiDeviceAction(toggled, buttonText));
    }

    public event Action? MoveToRoomRequested;

    [RelayCommand]
    private void MoveToRoom() => MoveToRoomRequested?.Invoke();

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-reading device {DeviceId} after a climate change failed")]
    private static partial void LogClimateRereadFailed(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reading device {DeviceId} back after a refused command failed")]
    private static partial void LogRefusedCommandRereadFailed(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Area labels of device {DeviceId} could not be read; the device's own names show")]
    private static partial void LogAreaLabelsUnreadable(ILogger logger, Exception exception, Guid deviceId);
}

public enum DeviceSheetKind
{
    Control,

    Outlet,

    Reading,

    Camera,

    Climate,

    Vacuum,
}

public enum HistorySegment
{
    Last24Hours,

    Last7Days,
}
