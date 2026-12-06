using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Devices;

public sealed partial class CameraTileStill : ObservableObject
{
    public const double PreviewTileHeight = 200;

    public const double UnsetHeight = -1;

    private readonly ICameraStills? stills;
    private readonly ISettingsService settings;
    private readonly CameraPreviewRequests requests;
    private DeviceTileState? tile;
    private Guid? cameraId;
    private int generation;
    private Task settled = Task.CompletedTask;

    public CameraTileStill(ICameraStills? stills, ISettingsService settings, CameraPreviewRequests requests)
    {
        this.stills = stills;
        this.settings = settings;
        this.requests = requests;
        ToggleCommand = new RelayCommand(Toggle);
    }

    public IRelayCommand ToggleCommand { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStill), nameof(TileHeightRequest))]
    public partial byte[]? Bytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewButtonText))]
    public partial bool Requested { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPreviewButton))]
    public partial bool? AutoPreview { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPreviewButton))]
    public partial bool OffersPreview { get; set; }

    public bool HasStill => Bytes is { Length: > 0 };

    public double TileHeightRequest => HasStill ? PreviewTileHeight : UnsetHeight;

    public string PreviewButtonText => Requested ? "Hide preview" : "Show preview";

    public bool ShowsPreviewButton => OffersPreview && AutoPreview == false;

    public Task Settled => settled;

    public void Bind(DeviceTileState? state)
    {
        var generationNow = ++generation;
        tile = state;
        if (state is not { WantsStill: true } || stills is null)
        {
            if (state is { PictureHidden: true } hidden)
            {
                stills?.Forget(hidden.DeviceId);
            }

            cameraId = null;
            Bytes = null;
            Requested = false;
            OffersPreview = false;
            settled = Task.CompletedTask;
            return;
        }

        if (cameraId != state.DeviceId)
        {
            Bytes = null;
        }

        cameraId = state.DeviceId;
        Requested = requests.Contains(state.DeviceId);
        OffersPreview = true;
        settled = BindAsync(state.DeviceId, generationNow);
    }

    public void Release()
    {
        generation++;
        Bytes = null;
        settled = Task.CompletedTask;
    }

    public void Rebind() => Bind(tile);

    private void Toggle()
    {
        if (tile is not { WantsStill: true } wanted)
        {
            return;
        }

        if (Requested)
        {
            requests.Remove(wanted.DeviceId);
            Requested = false;
            Release();
            return;
        }

        requests.Add(wanted.DeviceId);
        Requested = true;
        settled = ReadAsync(wanted.DeviceId, ++generation);
    }

    private async Task BindAsync(Guid id, int mine)
    {
        var auto = await ReadAutoAsync().ConfigureAwait(true);
        if (mine != generation)
        {
            return;
        }

        AutoPreview = auto;
        if (!auto && !Requested)
        {
            Bytes = null;
            return;
        }

        await ReadAsync(id, mine).ConfigureAwait(true);
    }

    private async Task<bool> ReadAutoAsync()
    {
        try
        {
            return await settings.GetAutoPreviewCamerasEnabledAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ReadAsync(Guid id, int mine)
    {
        CameraStill? still = null;
        try
        {
            still = await stills!.GetAsync(id, refresh: false, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception)
        {
        }

        if (mine == generation && still is not null)
        {
            Bytes = still.Bytes;
        }
    }
}
