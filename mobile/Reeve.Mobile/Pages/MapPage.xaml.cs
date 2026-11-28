using System.ComponentModel;
using System.Globalization;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

using Application = Microsoft.Maui.Controls.Application;

public partial class MapPage : ContentPage
{
    private readonly MapViewModel viewModel;

    private MapFrame? pendingFrame;
    private bool mapReady;

    public MapPage(MapViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = this.viewModel = viewModel;

#if ANDROID
        MapView.Source = new UrlWebViewSource { Url = MapWebBridge.LocalPageUrl };
#endif

        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        viewModel.Activated += OnTabActivated;
    }

    private void OnTabActivated(object? sender, EventArgs e) => PushTheme();

    private void PushTheme()
    {
        if (!mapReady)
        {
            return;
        }

        Dispatcher.Dispatch(async () =>
        {
            try
            {
                var isDark = Application.Current?.RequestedTheme == AppTheme.Dark;
                await MapView.EvaluateJavaScriptAsync(MapWebBridge.BuildSetThemeScript(isDark));
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Map theme push failed: {exception.Message}");
            }
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MapViewModel.Frame))
        {
            PushFrame(viewModel.Frame);
        }
    }

    private void PushFrame(MapFrame? frame)
    {
        if (frame is null)
        {
            return;
        }

        if (!mapReady)
        {
            pendingFrame = frame;
            return;
        }

        PushTheme();

        Dispatcher.Dispatch(async () =>
        {
            try
            {
                await MapView.EvaluateJavaScriptAsync(MapWebBridge.BuildSetFrameScript(frame));
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Map frame push failed: {exception.Message}");
            }
        });
    }

    private void OnMapNavigated(object? sender, WebNavigatedEventArgs e)
    {
        mapReady = MapWebBridge.IsLocalPage(e.Url);
        if (!mapReady)
        {
            return;
        }

        PushTheme();

        var frame = pendingFrame ?? viewModel.Frame;
        pendingFrame = null;
        PushFrame(frame);
    }

    private void OnMapNavigating(object? sender, WebNavigatingEventArgs e)
    {
        if (MapWebBridge.TryReadDeviceTap(e.Url, out var deviceId))
        {
            e.Cancel = true;
            viewModel.SelectDevice(deviceId);
            return;
        }

        var decision = MapWebBridge.DecideNavigation(e.Url);
        if (decision == MapNavigationDecision.Allow)
        {
            mapReady = false;
            return;
        }

        e.Cancel = true;
        if (decision == MapNavigationDecision.OpenExternally && Uri.TryCreate(e.Url, UriKind.Absolute, out var uri))
        {
            _ = Launcher.Default.OpenAsync(uri);
        }
    }
}

public sealed class StringNotEmptyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrWhiteSpace(s);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => false;
}
