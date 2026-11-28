using System.ComponentModel;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

public partial class CameraSheetView : ContentView
{
    private const string Blank = "about:blank";

    private static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(1);

    private DeviceDetailViewModel? viewModel;
    private CameraPictureViewModel? picture;
    private IDispatcherTimer? probeTimer;
    private bool probing;
    private string? shownUrl;
    private int navigationGeneration;
    private int navigatingGeneration = -1;
    private CameraPictureState lastState = CameraPictureState.Idle;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private Window? watchedWindow;

    public CameraSheetView()
    {
        InitializeComponent();

        Loaded += (_, _) => WatchWindow();
        Unloaded += (_, _) =>
        {
            UnwatchWindow();
            Stop();
        };
        SizeChanged += (_, _) => OnPropertyChanged(nameof(PictureHeight));
        Scroller.SizeChanged += (_, _) => OnPropertyChanged(nameof(PictureHeight));
        Picture.ClaimWhile = () => viewModel?.IsCameraFullScreen == true;
    }

    private void WatchWindow()
    {
        UnwatchWindow();
        watchedWindow = Window;
        if (watchedWindow is not null)
        {
            watchedWindow.SizeChanged += OnWindowSizeChanged;
        }
    }

    private void UnwatchWindow()
    {
        if (watchedWindow is not null)
        {
            watchedWindow.SizeChanged -= OnWindowSizeChanged;
            watchedWindow = null;
        }
    }

    private void OnWindowSizeChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(PictureHeight));

    private static IServiceProvider? Services => Application.Current?.Handler?.MauiContext?.Services;

    public double PictureHeight
    {
        get
        {
            var window = Window ?? Application.Current?.Windows.FirstOrDefault();
            var width = (Width > 0 ? Width : (window?.Width ?? 360)) - 32;
            var windowHeight = window is { Height: > 0 } ? window.Height : 640;
            var visible = Scroller.Height > 0 ? Math.Min(Scroller.Height, windowHeight) : windowHeight;
            return CameraPictureLayout.PictureHeight(width, visible, viewModel is { IsCameraFullScreen: true });
        }
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (picture is not null)
        {
            picture.RetryRequested -= OnRetryRequested;
            picture.PropertyChanged -= OnPictureChanged;
        }

        viewModel = BindingContext as DeviceDetailViewModel;
        picture = viewModel?.Picture;
        lastState = CameraPictureState.Idle;

        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        if (picture is not null)
        {
            picture.RetryRequested += OnRetryRequested;
            picture.PropertyChanged += OnPictureChanged;
        }

        Show();
    }

    private void OnPictureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CameraPictureViewModel.State) || picture is null)
        {
            return;
        }

        var previous = lastState;
        lastState = picture.State;
        if (previous == CameraPictureState.Idle && picture.State == CameraPictureState.Connecting)
        {
            Show();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceDetailViewModel.CameraEmbedUrl))
        {
            Show();
        }
        else if (e.PropertyName is nameof(DeviceDetailViewModel.IsCameraFullScreen))
        {
            ApplyFullScreen(viewModel?.IsCameraFullScreen == true);
        }
    }

    private void ApplyFullScreen(bool full)
    {
        Scroller.Orientation = full ? ScrollOrientation.Neither : ScrollOrientation.Vertical;
        Top.Padding = full ? new Thickness(0) : new Thickness(16, 0, 16, 8);
        PictureShape.CornerRadius = full ? new CornerRadius(0) : new CornerRadius(12);
        OnPropertyChanged(nameof(PictureHeight));
        ApplyZoomable();
    }

    private void ApplyZoomable()
    {
        var script = CameraEmbed.SetZoomableScript(viewModel?.IsCameraFullScreen == true);
        Dispatcher.Dispatch(async () =>
        {
            try
            {
                await Picture.EvaluateJavaScriptAsync(script);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Camera zoom switch failed: {exception.Message}");
            }
        });
    }

    private void Show()
    {
        OnPropertyChanged(nameof(PictureHeight));

        var url = viewModel?.CameraEmbedUrl;
        if (string.IsNullOrEmpty(url))
        {
            Stop();
            return;
        }

        if (url == shownUrl)
        {
            StartProbing();
            return;
        }

        Navigate(url);
    }

    private void Navigate(string url)
    {
        var services = Services;
        services?.GetService<IWebViewSessionBridge>()?.Prepare(services.GetService<ISessionManager>()?.BaseUrl);

        shownUrl = url;
        navigationGeneration++;
        picture?.NavigationStarting();
        Picture.Source = url;
        StartProbing();
    }

    private void OnRetryRequested(object? sender, EventArgs e)
    {
        var url = viewModel?.CameraEmbedUrl;
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        Picture.Source = Blank;
        Navigate(url);
    }

    private void StartProbing()
    {
        probeTimer ??= CreateProbeTimer();
        if (probeTimer is { IsRunning: false })
        {
            probeTimer.Start();
        }
    }

    private IDispatcherTimer? CreateProbeTimer()
    {
        if (Dispatcher is null)
        {
            return null;
        }

        var timer = Dispatcher.CreateTimer();
        timer.Interval = ProbeEvery;
        timer.Tick += (_, _) => OnProbeTick();
        return timer;
    }

    private void OnProbeTick()
    {
        try
        {
            picture?.Tick();
            _ = ProbeAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Camera picture tick failed: {exception.Message}");
        }
    }

    private async Task ProbeAsync()
    {
        var current = picture;
        if (current is null || probing || current.State is CameraPictureState.Idle or CameraPictureState.Hidden)
        {
            return;
        }

        probing = true;
        try
        {
            var answer = await Picture.EvaluateJavaScriptAsync(CameraEmbed.ProbeScript).WaitAsync(ProbeTimeout);
            if (ReferenceEquals(current, picture))
            {
                current.Observe(CameraEmbed.ParseProbe(answer));
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Camera picture probe failed: {exception.Message}");
        }
        finally
        {
            probing = false;
        }
    }

    private async void OnToggleRowTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is null ||
                sender is not BindableObject { BindingContext: ToggleControlRow { IsControllable: true } row })
            {
                return;
            }

            await viewModel.PressToggleAsync(row);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Camera toggle failed: {exception.Message}");
        }
    }

    private async void OnEnumOptionTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is null || sender is not Element element ||
                element.BindingContext is not EnumControlRow.EnumOption option)
            {
                return;
            }

            for (var parent = element.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent.BindingContext is not EnumControlRow row)
                {
                    continue;
                }

                await viewModel.PressEnumOptionAsync(row, option.Token);
                return;
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Camera option failed: {exception.Message}");
        }
    }

    private void OnPictureNavigating(object? sender, WebNavigatingEventArgs e) => navigatingGeneration = navigationGeneration;

    private void OnPictureNavigated(object? sender, WebNavigatedEventArgs e)
    {
        if (!string.Equals(e.Url, Blank, StringComparison.Ordinal) && navigatingGeneration == navigationGeneration)
        {
            if (e.Result == WebNavigationResult.Success)
            {
                picture?.NavigationSucceeded();
            }
            else
            {
                picture?.NavigationFailed();
            }
        }

        ApplyZoomable();
    }

    public void Stop()
    {
        probeTimer?.Stop();
        shownUrl = null;
        navigationGeneration++;
        picture?.NavigationStarting();

        Picture.Source = Blank;
    }
}
