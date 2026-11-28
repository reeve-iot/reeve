using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Controls;

public partial class BabyMonitorTileView : ContentView
{
    private const string Blank = "about:blank";

    private BabyMonitorTileViewModel? viewModel;
    private double viewportHeight;

    public BabyMonitorTileView()
    {
        InitializeComponent();
        Picture.Navigated += (_, _) => ApplyZoomable();
        Picture.ClaimWhile = () => viewModel?.IsFullScreen == true;
        PictureBox.SizeChanged += (_, _) => ApplyPictureSize();
        Unloaded += (_, _) => Picture.Source = Blank;
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();
        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        viewModel = BindingContext as BabyMonitorTileViewModel;
        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        Show();
        ApplyPictureSize();
    }

    public void SetViewportHeight(double height)
    {
        viewportHeight = height;
        ApplyPictureSize();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BabyMonitorTileViewModel.PictureUrl))
        {
            Show();
        }
        else if (e.PropertyName is nameof(BabyMonitorTileViewModel.IsFullScreen))
        {
            ApplyPictureSize();
        }
    }

    private void ApplyPictureSize()
    {
        var full = viewModel?.IsFullScreen == true;
        Card.StrokeThickness = full ? 0 : 1;
        CardShape.CornerRadius = full ? new CornerRadius(0) : new CornerRadius(16);
        var fit = viewportHeight > 0 && (full || PictureBox.Width > 0)
            ? CameraPictureLayout.PictureHeight(PictureBox.Width, viewportHeight, full)
            : PictureBox.Width * 9 / 16;
        var height = full ? fit : Math.Max(120, fit);
        PictureBox.HeightRequest = height;
        ApplyZoomable();
    }

    private void ApplyZoomable()
    {
        var script = CameraEmbed.SetZoomableScript(viewModel?.IsFullScreen == true);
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
        var url = viewModel?.PictureUrl;
        if (string.IsNullOrEmpty(url) || url == Blank)
        {
            Picture.Source = Blank;
            return;
        }

        ServiceProviderAccessor.Services.GetService<IWebViewSessionBridge>()?.Prepare(viewModel?.BaseUrl);
        Picture.Source = url;
    }
}
