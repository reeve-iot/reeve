using System.Collections.Specialized;
using System.ComponentModel;
using Reeve.Mobile.Controls;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class BabyMonitorPage : ContentPage
{
    private readonly BabyMonitorViewModel viewModel;
    private readonly Dictionary<BabyMonitorTileViewModel, BabyMonitorTileView> views = [];
    private IDisposable? immersive;

    public BabyMonitorPage()
    {
        InitializeComponent();
        viewModel = ServiceProviderAccessor.GetRequiredService<BabyMonitorViewModel>();
        BindingContext = viewModel;
        viewModel.Tiles.CollectionChanged += OnTilesChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Host.SizeChanged += (_, _) => SizeTiles();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await viewModel.AppearingAsync();
    }

    protected override void OnDisappearing()
    {
        viewModel.Disappearing();
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (viewModel.IsFullScreen)
        {
            viewModel.ExitFullScreen();
            return true;
        }

        return base.OnBackButtonPressed();
    }

    private async void OnCloseTapped(object? sender, TappedEventArgs e) => await Navigation.PopModalAsync();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(BabyMonitorViewModel.IsFullScreen))
        {
            return;
        }

        var full = viewModel.IsFullScreen;
        if (full)
        {
            _ = Host.ScrollToAsync(0, 0, false);
        }

        Stack.Padding = full ? new Thickness(0) : new Thickness(16, 24);
        Host.Orientation = full ? ScrollOrientation.Neither : ScrollOrientation.Vertical;
        if (full)
        {
            Root.SafeAreaEdges = SafeAreaEdges.None;
            Host.SafeAreaEdges = SafeAreaEdges.None;
            SafeAreaEdges = SafeAreaEdges.None;
        }
        else
        {
            Root.ClearValue(Microsoft.Maui.Controls.Layout.SafeAreaEdgesProperty);
            Host.ClearValue(ScrollView.SafeAreaEdgesProperty);
            ClearValue(SafeAreaEdgesProperty);
        }

        if (full)
        {
            immersive ??= ServiceProviderAccessor.GetRequiredService<IImmersiveMode>().Enter(this, viewModel.ExitFullScreen);
        }
        else
        {
            immersive?.Dispose();
            immersive = null;
        }

        LayoutTiles();
        SizeTiles();
    }

    private void SizeTiles()
    {
        foreach (var view in views.Values)
        {
            view.SetViewportHeight(Host.Height);
        }
    }

    private void OnTilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var gone in views.Keys.Where(tile => !viewModel.Tiles.Contains(tile)).ToList())
        {
            TileGrid.Remove(views[gone]);
            views.Remove(gone);
        }

        foreach (var tile in viewModel.Tiles.Where(tile => !views.ContainsKey(tile)))
        {
            var view = new BabyMonitorTileView { BindingContext = tile };
            views[tile] = view;
            TileGrid.Add(view);
        }

        LayoutTiles();
        SizeTiles();
    }

    private void LayoutTiles()
    {
        var count = viewModel.Tiles.Count;
        var columns = count >= 3 && !viewModel.IsFullScreen ? 2 : 1;
        var gap = viewModel.IsFullScreen ? 0 : 8;
        TileGrid.ColumnSpacing = gap;
        TileGrid.RowSpacing = gap;
        TileGrid.RowDefinitions.Clear();
        TileGrid.ColumnDefinitions.Clear();
        for (var column = 0; column < columns; column++)
        {
            TileGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        }

        for (var row = 0; row < (count + columns - 1) / columns; row++)
        {
            TileGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        for (var index = 0; index < count; index++)
        {
            var view = views[viewModel.Tiles[index]];
            Grid.SetRow(view, index / columns);
            Grid.SetColumn(view, index % columns);
        }
    }
}
