using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Core.ViewModels.BabyMonitor;

public static class BabyMonitorHealth
{
    public const string CameraOffline = "camera-offline";
    public const string NoPicture = "no-picture";
}

public sealed partial class BabyMonitorTileViewModel : ObservableObject
{
    private const string Blank = "about:blank";

    private readonly IBabyMonitorSessions sessions;
    private readonly IReeveApiClient devices;
    private readonly Func<string?> baseUrl;
    private readonly TimeProvider timeProvider;
    private readonly IMainThreadDispatcher dispatcher;
    private readonly TimeZoneInfo zone;
    private Guid? cameraId;
    private bool canControlCamera;
    private bool padRequested;
    private int padGeneration;
    private Guid? openEpisode;

    public BabyMonitorTileViewModel(
        Guid profileId,
        string profileName,
        Guid? cameraId,
        string? cameraName,
        bool canControlCamera,
        IBabyMonitorSessions sessions,
        IReeveApiClient devices,
        Func<string?> baseUrl,
        TimeProvider timeProvider,
        IMainThreadDispatcher dispatcher,
        TimeZoneInfo? localZone = null)
    {
        ProfileId = profileId;
        ProfileName = profileName;
        CameraName = cameraName ?? string.Empty;
        this.cameraId = cameraId;
        this.canControlCamera = canControlCamera;
        this.sessions = sessions;
        this.devices = devices;
        this.baseUrl = baseUrl;
        this.timeProvider = timeProvider;
        this.dispatcher = dispatcher;
        zone = localZone ?? TimeZoneInfo.Local;
    }

    public Guid ProfileId { get; }

    public ObservableCollection<string> RecentLines { get; } = [];

    [ObservableProperty]
    public partial string ProfileName { get; set; }

    [ObservableProperty]
    public partial string CameraName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PictureUrl))]
    [NotifyPropertyChangedFor(nameof(CanFullScreen))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenButton))]
    public partial bool PictureActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PictureUrl))]
    public partial bool AudioOn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPad))]
    public partial CameraPtzPadRow? PadRow { get; set; }

    [ObservableProperty]
    public partial ReadinessLight CameraLight { get; set; } = ReadinessLight.Green;

    [ObservableProperty]
    public partial ReadinessLight PictureLight { get; set; } = ReadinessLight.Green;

    [ObservableProperty]
    public partial string AlarmText { get; set; } = "Starting";

    [ObservableProperty]
    public partial ReadinessLight AlarmLight { get; set; } = ReadinessLight.Amber;

    [ObservableProperty]
    public partial bool ShowOkButton { get; set; }

    [ObservableProperty]
    public partial bool ShowTestButton { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotFullScreen))]
    [NotifyPropertyChangedFor(nameof(FullScreenLabel))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenButton))]
    public partial bool IsFullScreen { get; set; }

    [ObservableProperty]
    public partial bool IsShown { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsAttention))]
    public partial string? AttentionText { get; set; }

    public event Action<BabyMonitorTileViewModel>? FullScreenToggleRequested;

    public bool HasPad => PadRow is not null;

    public bool IsNotFullScreen => !IsFullScreen;

    public bool NeedsAttention => AttentionText is not null;

    public bool CanFullScreen => PictureUrl != Blank;

    public bool ShowFullScreenButton => IsFullScreen || CanFullScreen;

    public string FullScreenLabel => IsFullScreen ? BabyMonitorCopy.ExitFullScreen : BabyMonitorCopy.EnterFullScreen;

    public string PictureUrl
    {
        get
        {
            if (!PictureActive || cameraId is not { } id || CameraEmbed.BuildUrl(baseUrl(), id) is not { } url)
            {
                return Blank;
            }

            return AudioOn ? url + "?audio=1" : url;
        }
    }

    public string? BaseUrl => baseUrl();

    public void SetProfile(BabyMonitorMyProfileResponse? profile)
    {
        if (profile is null)
        {
            return;
        }

        var cameraChanged = cameraId != profile.CameraDeviceId;
        var controlChanged = canControlCamera != profile.CanControlCamera;
        cameraId = profile.CameraDeviceId;
        canControlCamera = profile.CanControlCamera;
        CameraName = profile.CameraName;
        if (cameraChanged)
        {
            OnPropertyChanged(nameof(PictureUrl));
            OnPropertyChanged(nameof(CanFullScreen));
            OnPropertyChanged(nameof(ShowFullScreenButton));
        }

        if (cameraChanged || controlChanged)
        {
            padGeneration++;
            padRequested = false;
            PadRow = null;
        }
    }

    public void Apply(MonitorSessionView view)
    {
        ProfileName = view.ProfileName;
        openEpisode = view.OpenEpisodeId;
        var health = view.State?.Health ?? [];
        CameraLight = health.Contains(BabyMonitorHealth.CameraOffline) ? ReadinessLight.Red : ReadinessLight.Green;
        PictureLight = health.Contains(BabyMonitorHealth.NoPicture) ? ReadinessLight.Red : ReadinessLight.Green;
        (AlarmText, AlarmLight) = view.Phase switch
        {
            MonitorPhase.Alarming when view.Ring == RingKind.Test => ("Test alarm", ReadinessLight.Red),
            MonitorPhase.Alarming => ("Ringing", ReadinessLight.Red),
            MonitorPhase.ConnectionLost => ("Not watching", ReadinessLight.Red),
            MonitorPhase.Starting => ("Starting", ReadinessLight.Amber),
            _ => ("Watching", ReadinessLight.Green),
        };
        ShowOkButton = view.HasAlarm || view.Ring == RingKind.Lost;
        ShowTestButton = view.Phase == MonitorPhase.Active;

        AttentionText = BabyMonitorCopy.Attention(
            view.ProfileName,
            AlarmLight == ReadinessLight.Green ? null : AlarmText,
            view.HasAlarm && view.Phase != MonitorPhase.Alarming,
            CameraLight == ReadinessLight.Red,
            PictureLight == ReadinessLight.Red,
            health.Contains(BabyMonitorReasons.NotListening));

        var lines = BabyMonitorRecentEventFormatter.Lines(view.State?.RecentEvents, zone);
        if (!lines.SequenceEqual(RecentLines))
        {
            RecentLines.Clear();
            foreach (var line in lines)
            {
                RecentLines.Add(line);
            }
        }
    }

    public async Task EnsurePadAsync(CancellationToken cancellationToken = default)
    {
        if (padRequested || !canControlCamera || cameraId is not { } id)
        {
            return;
        }

        padRequested = true;
        var generation = padGeneration;
        try
        {
            var detail = await devices.GetDeviceAsync(id, cancellationToken).ConfigureAwait(false);
            if (detail.AvailabilityDescriptor is not { } descriptor)
            {
                return;
            }

            Task SendBatch(IReadOnlyList<DeviceCommandValue> values)
                => devices.SendCanonicalCommandAsync(id, new DeviceCommand(descriptor.DeviceType, values), CancellationToken.None);

            var built = DeviceControlRowBuilder.Build(detail, true, value => SendBatch([value]));
            var groups = CameraCapabilityGroups.Build(built.Controls.Concat(built.Readings), true, SendBatch, timeProvider, dispatcher.Post);
            var pad = groups.Groups
                .FirstOrDefault(group => group.Slug == CameraCapabilityGroups.PtzSlug)?
                .Rows.OfType<CameraPtzPadRow>().FirstOrDefault();
            dispatcher.Post(() =>
            {
                if (generation == padGeneration)
                {
                    PadRow = pad;
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation == padGeneration)
            {
                padRequested = false;
            }
        }
    }

    [RelayCommand]
    private Task AcknowledgeAsync() => sessions.AcknowledgeAsync(ProfileId, openEpisode);

    [RelayCommand]
    private void ToggleFullScreen()
    {
        if (IsFullScreen || CanFullScreen)
        {
            FullScreenToggleRequested?.Invoke(this);
        }
    }

    [RelayCommand]
    private Task TestAlarmAsync() => sessions.SendTestAsync(ProfileId);
}
