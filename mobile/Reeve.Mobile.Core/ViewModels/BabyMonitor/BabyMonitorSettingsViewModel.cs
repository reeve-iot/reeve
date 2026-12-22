using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Core.ViewModels.BabyMonitor;

public sealed partial class BabyMonitorSettingsViewModel(IBabyMonitorLocalStore store, IAlarmPlayer player, IBabyMonitorAutoStop autoStop) : ObservableObject
{
    private bool loading;
    private double? dragPosition;
    private bool dragMoved;
    private string? entryText;
    private bool typingEntry;

    public static string[] SoundChoices { get; } = ["System alarm", "Chime", "Pulse"];

    [ObservableProperty]
    public partial bool SoundEnabled { get; set; } = true;

    [ObservableProperty]
    public partial int SoundIndex { get; set; }

    [ObservableProperty]
    public partial bool RingWhenBroken { get; set; } = true;

    [ObservableProperty]
    public partial bool AutoStopEnabled { get; set; }

    [ObservableProperty]
    public partial TimeSpan AutoStopTime { get; set; } = new(7, 0, 0);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeSlider), nameof(VolumeText), nameof(VolumeEntry))]
    public partial int VolumePercent { get; set; } = AlarmVolume.DefaultPercent;

    public double VolumeSlider
    {
        get => dragPosition ?? CurrentPosition;
        set
        {
            if (dragPosition is not null)
            {
                dragPosition = value;
                dragMoved = true;
                OnPropertyChanged(nameof(VolumeText));
                return;
            }

            MoveSlider(value, force: false);
        }
    }

    public string VolumeText => $"{(dragPosition is { } position && dragMoved ? PercentAtPosition(position) : VolumePercent)} %";

    public string VolumeEntry
    {
        get => entryText ?? VolumePercent.ToString(CultureInfo.InvariantCulture);
        set
        {
            entryText = value;
            if (int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var typed)
                && typed is >= AlarmVolume.MinPercent and <= AlarmVolume.MaxPercent)
            {
                typingEntry = true;
                try
                {
                    VolumePercent = typed;
                }
                finally
                {
                    typingEntry = false;
                }
            }
        }
    }

    private static int PercentAtPosition(double position) => AlarmVolume.PercentAt((int)Math.Round(position));

    private double CurrentPosition => AlarmVolume.PositionOf(VolumePercent);

    public BabyMonitorPhoneSettings Current => new(
        SoundEnabled ? AlarmStyle.SoundAndVibration : AlarmStyle.VibrationOnly,
        (AlarmSound)Math.Clamp(SoundIndex, 0, SoundChoices.Length - 1),
        AutoStopEnabled ? TimeOnly.FromTimeSpan(AutoStopTime) : null,
        VolumePercent,
        RingWhenBroken);

    [RelayCommand]
    public async Task AppearingAsync()
    {
        var settings = await store.GetSettingsAsync().ConfigureAwait(true);
        loading = true;
        try
        {
            SoundEnabled = settings.Style == AlarmStyle.SoundAndVibration;
            SoundIndex = (int)settings.Sound;
            VolumePercent = AlarmVolume.Normalize(settings.VolumePercent);
            entryText = null;
            RingWhenBroken = settings.RingWhenBroken;
            AutoStopEnabled = settings.AutoStopAt is not null;
            AutoStopTime = settings.AutoStopAt?.ToTimeSpan() ?? AutoStopTime;
        }
        finally
        {
            loading = false;
        }
    }

    [RelayCommand]
    private void VolumeDragStarted()
    {
        dragPosition = CurrentPosition;
        dragMoved = false;
    }

    [RelayCommand]
    private void VolumeDragCompleted()
    {
        var position = dragPosition;
        var moved = dragMoved;
        dragPosition = null;
        dragMoved = false;
        if (position is { } released && moved)
        {
            MoveSlider(released, force: true);
        }
    }

    public void EndVolumeEntry()
    {
        entryText = null;
        OnPropertyChanged(nameof(VolumeEntry));
    }

    private void MoveSlider(double position, bool force)
    {
        if (force || (int)Math.Round(position) != CurrentPosition)
        {
            VolumePercent = PercentAtPosition(position);
        }

        OnPropertyChanged(nameof(VolumeSlider));
    }

    [RelayCommand]
    private void Preview() => player.Preview(Current);

    partial void OnSoundEnabledChanged(bool value) => Save();

    partial void OnSoundIndexChanged(int value) => Save();

    partial void OnVolumePercentChanged(int value)
    {
        if (!typingEntry)
        {
            entryText = null;
        }

        Save();
    }

    partial void OnRingWhenBrokenChanged(bool value) => Save();

    partial void OnAutoStopEnabledChanged(bool value) => Save(autoStopChanged: true);

    partial void OnAutoStopTimeChanged(TimeSpan value) => Save(autoStopChanged: true);

    private void Save(bool autoStopChanged = false)
    {
        if (!loading)
        {
            _ = SaveAsync(Current, autoStopChanged);
        }
    }

    private async Task SaveAsync(BabyMonitorPhoneSettings settings, bool autoStopChanged)
    {
        try
        {
            await store.SetSettingsAsync(settings).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        if (autoStopChanged)
        {
            autoStop.AutoStopChanged(settings.AutoStopAt);
        }
    }
}
