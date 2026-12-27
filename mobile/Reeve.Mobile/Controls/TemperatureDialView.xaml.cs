using System.ComponentModel;
using System.Globalization;
using Reeve.Mobile.Charts;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

public partial class TemperatureDialView : ContentView
{
    private readonly TemperatureDialDrawable dialDrawable = new();
    private DeviceDetailViewModel? viewModel;

    public TemperatureDialView()
    {
        InitializeComponent();

        ApplyDialColors();
        DialView.Drawable = dialDrawable;
        Application.Current?.RequestedThemeChanged += OnThemeChanged;
    }

    public string SetpointText { get; private set; } = string.Empty;

    public string TargetLabel { get; private set; } = "TARGET";

    public string CurrentText { get; private set; } = string.Empty;

    private NumberControlRow? Row => viewModel is null ? null : VesselCaption.VesselRowOf(viewModel.ControlRows);

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        viewModel = BindingContext as DeviceDetailViewModel;

        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        Refresh();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceDetailViewModel.Level) or nameof(DeviceDetailViewModel.Device))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        var row = Row;
        var level = Math.Clamp(viewModel?.Level ?? 0d, 0d, 1d);

        dialDrawable.Fraction = level;
        dialDrawable.IsControllable = row?.IsControllable ?? false;
        DialView.Invalidate();

        if (row is null)
        {
            SetpointText = CanonicalValueFormatter.Missing;
            CurrentText = string.Empty;
        }
        else
        {
            var setpoint = row.Minimum + (level * (row.Maximum - row.Minimum));
            SetpointText = $"{setpoint.ToString("0.#", CultureInfo.CurrentCulture)}{DegreeSuffix(row.Unit)}";
            TargetLabel = row.Label.ToUpperInvariant();
            CurrentText = DescribeCurrent();
        }

        OnPropertyChanged(nameof(SetpointText));
        OnPropertyChanged(nameof(TargetLabel));
        OnPropertyChanged(nameof(CurrentText));
    }

    private string DescribeCurrent()
    {
        var readings = viewModel?.ReadingRows.OfType<ReadingControlRow>().ToList() ?? [];
        var sibling = Row is { } row ? ChannelMemberKeys.Sibling(row.Key, ChannelMemberKeys.CurrentTemperature) : null;
        var current = sibling is not null
            ? readings.FirstOrDefault(r => string.Equals(r.Key, sibling, StringComparison.Ordinal))
            : readings
                .Where(r => !ChannelMemberKeys.IsChannelKey(r.Key))
                .FirstOrDefault(r => r.Key.Contains("currentTemperature", StringComparison.OrdinalIgnoreCase) ||
                                     r.Key.Contains("temperature", StringComparison.OrdinalIgnoreCase));

        return current is null ? string.Empty : $"Now {current.ValueDisplay}";
    }

    private static string DegreeSuffix(string? unit) => unit switch
    {
        "celsius" or "fahrenheit" or "kelvin" => "°",
        _ => CanonicalValueFormatter.Unit(unit) is { Length: > 0 } suffix ? $" {suffix}" : string.Empty,
    };

    private bool holdingDial;

    private async void OnDialPressed(object? sender, TouchEventArgs e)
    {
        if (e.Touches.Length == 0 || Row is not { IsControllable: true })
        {
            return;
        }

        var size = Math.Min(DialView.Width, DialView.Height);
        var touch = e.Touches[0];
        if (!DialGeometry.IsOnRing(touch.X - (DialView.Width / 2d), touch.Y - (size / 2d), size))
        {
            return;
        }

        HoldDial(true);
        await TurnDialAsync(e);
    }

    private async void OnDialDragged(object? sender, TouchEventArgs e)
    {
        if (holdingDial)
        {
            await TurnDialAsync(e);
        }
    }

    private void HoldDial(bool hold)
    {
        holdingDial = hold;
#if ANDROID
        Platforms.Android.GestureClaim.Disallow(DialView.Handler?.PlatformView as Android.Views.View, hold);
#endif
    }

    private async Task TurnDialAsync(TouchEventArgs e)
    {
        if (viewModel is null || e.Touches.Length == 0 || Row is not { IsControllable: true } row)
        {
            return;
        }

        var touch = e.Touches[0];
        var size = Math.Min(DialView.Width, DialView.Height);
        if (size <= 0)
        {
            return;
        }

        var centerX = DialView.Width / 2d;
        var centerY = size / 2d;
        var dx = touch.X - centerX;
        var dy = touch.Y - centerY;

        if ((dx * dx) + (dy * dy) < 24 * 24)
        {
            return;
        }

        var angle = Math.Atan2(dy, dx) * 180d / Math.PI;
        var value = DialGeometry.ValueFor(angle, row.Minimum, row.Maximum);

        await viewModel.SetLevelContinuousCommand.ExecuteAsync(
            DialGeometry.Fraction(value, row.Minimum, row.Maximum));
    }

    private async void OnDialReleased(object? sender, TouchEventArgs e)
    {
        if (!holdingDial)
        {
            return;
        }

        HoldDial(false);
        if (viewModel is not null)
        {
            await viewModel.CommitLevelCommand.ExecuteAsync(null);
        }
    }

    private void OnDialCancelled(object? sender, EventArgs e)
    {
        HoldDial(false);
        Refresh();
    }

    private Task StepAsync(double delta)
        => viewModel is not null && Row is { IsControllable: true }
            ? viewModel.StepLevelByAsync(delta)
            : Task.CompletedTask;

    private async void OnStepDown(object? sender, TappedEventArgs e) => await StepAsync(-DialGeometry.DefaultStep);

    private async void OnStepUp(object? sender, TappedEventArgs e) => await StepAsync(DialGeometry.DefaultStep);

    private void OnThemeChanged(object? sender, AppThemeChangedEventArgs e)
    {
        ApplyDialColors();
        DialView.Invalidate();
    }

    private void ApplyDialColors()
    {
        dialDrawable.Track = Resolve("Line", Colors.Gray);
        dialDrawable.Progress = Resolve("Brand", Colors.Orange);
        dialDrawable.HandleFill = Resolve("Sur2", Colors.White);
    }

    private static Color Resolve(string token, Color fallback)
    {
        var key = token + (Application.Current?.RequestedTheme == AppTheme.Light ? "Light" : "Dark");
        return Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color color
            ? color
            : fallback;
    }
}
