using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Reeve.Mobile.Core.Devices;

public enum CameraPictureState
{
    Idle,

    Connecting,

    Live,

    CantPlay,

    Hidden,
}

public enum CameraProbe
{
    Connecting,
    Live,
    Failed,
}

public sealed partial class CameraPictureViewModel : ObservableObject
{
    public const string CantPlayText = "Can't play";
    public const string RetryText = "Tap to retry";
    public const string ConnectingText = "Connecting…";
    public const string LiveText = "Live";
    public const string NoAddressText = "Reeve does not know where to find this camera.";

    public static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(45);

    public const int LossLooks = 2;

    private readonly ICameraStills? stills;
    private readonly TimeProvider timeProvider;
    private readonly TimeZoneInfo zone;
    private Guid? cameraId;
    private bool hasAddress;
    private bool pageReady;
    private CameraPrivacy privacy;
    private DateTimeOffset connectingSince;
    private int lossLooks;
    private int generation;
    private Task stillTask = Task.CompletedTask;

    public CameraPictureViewModel(ICameraStills? stills = null, TimeProvider? timeProvider = null, TimeZoneInfo? zone = null)
    {
        this.stills = stills;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.zone = zone ?? TimeZoneInfo.Local;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLive), nameof(ShowOverlay), nameof(ShowConnecting), nameof(ShowCantPlay), nameof(ShowHidden), nameof(HiddenText),
        nameof(ShowStill), nameof(ShowPlaceholder), nameof(StillCaption), nameof(CanRetry), nameof(HintText), nameof(Description))]
    public partial CameraPictureState State { get; set; } = CameraPictureState.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStill), nameof(ShowStill), nameof(ShowPlaceholder), nameof(StillCaption), nameof(Description))]
    public partial byte[]? StillBytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StillCaption))]
    public partial DateTimeOffset? StillAt { get; set; }

    public bool HasStill => StillBytes is { Length: > 0 };

    public bool IsLive => State == CameraPictureState.Live;

    public bool ShowOverlay => State is CameraPictureState.Connecting or CameraPictureState.CantPlay or CameraPictureState.Hidden;

    public bool ShowConnecting => State == CameraPictureState.Connecting;

    public bool ShowCantPlay => State == CameraPictureState.CantPlay;

    public bool ShowHidden => State == CameraPictureState.Hidden;

    public string HiddenText => CameraPrivacyRule.Notice(privacy) ?? string.Empty;

    public bool ShowStill => ShowOverlay && HasStill;

    public bool ShowPlaceholder => ShowOverlay && !HasStill;

    public bool CanRetry => State == CameraPictureState.CantPlay && hasAddress;

    public string HintText => hasAddress ? RetryText : NoAddressText;

    public string StillCaption => ShowStill && StillAt is { } at
        ? "Last picture " + TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture)
        : string.Empty;

    public string Description => State switch
    {
        CameraPictureState.Live => "Live picture",
        CameraPictureState.CantPlay => HasStill ? "Last picture, can't play" : "Can't play",
        CameraPictureState.Hidden => "Picture hidden",
        CameraPictureState.Connecting => HasStill ? "Last picture, connecting" : "Connecting",
        _ => string.Empty,
    };

    public Task StillLoaded => stillTask;

    public void Begin(Guid deviceId, bool addressKnown, CameraPrivacy cameraPrivacy = CameraPrivacy.None)
    {
        if (cameraId == deviceId && hasAddress == addressKnown && privacy == cameraPrivacy && State != CameraPictureState.Idle)
        {
            return;
        }

        var shutterEdge = cameraId == deviceId && addressKnown && hasAddress
            && State is CameraPictureState.Connecting or CameraPictureState.Live or CameraPictureState.CantPlay
            && privacy != CameraPrivacy.LivestreamPrivate && cameraPrivacy != CameraPrivacy.LivestreamPrivate;

        if (cameraId != deviceId || privacy != cameraPrivacy)
        {
            if (cameraId == deviceId)
            {
                stills?.Forget(deviceId);
            }

            generation++;
            StillBytes = null;
            StillAt = null;
        }

        cameraId = deviceId;
        hasAddress = addressKnown;
        privacy = cameraPrivacy;
        OnPropertyChanged(nameof(HiddenText));
        if (shutterEdge)
        {
            LoadStill(refresh: false);
            return;
        }

        if (cameraPrivacy == CameraPrivacy.LivestreamPrivate)
        {
            State = CameraPictureState.Hidden;
            return;
        }

        if (!addressKnown)
        {
            State = CameraPictureState.CantPlay;
            return;
        }

        EnterConnecting();
        LoadStill(refresh: false);
    }

    public void Stop()
    {
        generation++;
        cameraId = null;
        hasAddress = false;
        privacy = CameraPrivacy.None;
        StillBytes = null;
        StillAt = null;
        State = CameraPictureState.Idle;
    }

    public void Observe(CameraProbe probe)
    {
        if (!pageReady)
        {
            return;
        }

        switch (State, probe)
        {
            case (CameraPictureState.Connecting or CameraPictureState.CantPlay, CameraProbe.Live):
                lossLooks = 0;
                State = CameraPictureState.Live;
                break;
            case (CameraPictureState.Connecting, CameraProbe.Failed):
                State = CameraPictureState.CantPlay;
                break;
            case (CameraPictureState.Connecting, CameraProbe.Connecting):
                Tick();
                break;
            case (CameraPictureState.Live, CameraProbe.Live):
                lossLooks = 0;
                break;
            case (CameraPictureState.Live, CameraProbe.Failed):
                State = CameraPictureState.CantPlay;
                break;
            case (CameraPictureState.Live, CameraProbe.Connecting):
                if (++lossLooks >= LossLooks)
                {
                    EnterConnecting();
                }

                break;
        }
    }

    public void Tick()
    {
        if (State == CameraPictureState.Connecting && timeProvider.GetUtcNow() - connectingSince >= ConnectBudget)
        {
            State = CameraPictureState.CantPlay;
        }
    }

    public void NavigationStarting() => pageReady = false;

    public void NavigationSucceeded() => pageReady = true;

    public void NavigationFailed()
    {
        if (State is CameraPictureState.Connecting or CameraPictureState.Live)
        {
            State = CameraPictureState.CantPlay;
        }
    }

    public event EventHandler? RetryRequested;

    [RelayCommand]
    private void Retry()
    {
        if (!CanRetry || cameraId is null)
        {
            return;
        }

        EnterConnecting();
        LoadStill(refresh: true);
        RetryRequested?.Invoke(this, EventArgs.Empty);
    }

    private void EnterConnecting()
    {
        connectingSince = timeProvider.GetUtcNow();
        lossLooks = 0;
        State = CameraPictureState.Connecting;
    }

    private void LoadStill(bool refresh)
    {
        if (stills is null || cameraId is not { } id || CameraPrivacyRule.HidesStill(privacy))
        {
            return;
        }

        var mine = ++generation;
        stillTask = ReadStillAsync(id, refresh, mine);
    }

    private async Task ReadStillAsync(Guid id, bool refresh, int mine)
    {
        CameraStill? still = null;
        try
        {
            still = await stills!.GetAsync(id, refresh, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception)
        {
        }

        if (mine != generation)
        {
            return;
        }

        if (still is not null)
        {
            StillBytes = still.Bytes;
            StillAt = still.FetchedAt;
        }
        else if (!refresh)
        {
            StillBytes = null;
            StillAt = null;
        }
    }
}
