using System.Collections.Specialized;
using System.ComponentModel;
using Reeve.Mobile.Charts;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

public partial class ReadingSheetView : ContentView
{
    private static readonly IReadOnlyList<SensorReadoutCell> NoCells = Array.Empty<SensorReadoutCell>();

    private readonly HistoryChartDrawable chartDrawable = new();
    private readonly HumiditySparklineDrawable sparklineDrawable = new();

    private DeviceDetailViewModel? viewModel;

    public ReadingSheetView()
    {
        InitializeComponent();

        ApplyDrawableColors();
        ChartView.Drawable = chartDrawable;
        SparklineView.Drawable = sparklineDrawable;
    }

    public string HeroValue { get; private set; } = CanonicalValueFormatter.Missing;

    public string HeroUnit { get; private set; } = string.Empty;

    public IReadOnlyList<SensorReadoutCell> MiniCells { get; private set; } = NoCells;

    public string MetaText { get; private set; } = string.Empty;

    public bool HasMeta => MetaText.Length > 0;

    public SoilMoistureLevel? HeroMoisture { get; private set; }

    public bool HasChartReadout => viewModel?.ChartReadout is not null;

    public string ChartReadoutValue => viewModel?.ChartReadout?.ValueLabel ?? string.Empty;

    public string ChartReadoutTime => viewModel?.ChartReadout?.TimeLabel ?? string.Empty;

    public string TimeLabel0 => TimeLabel(0);

    public string TimeLabel1 => TimeLabel(1);

    public string TimeLabel2 => TimeLabel(2);

    public string TimeLabel3 => TimeLabel(3);

    private string TimeLabel(int index)
    {
        var labels = viewModel?.ChartAxis.TimeLabels;
        return labels is not null && index < labels.Count ? labels[index] : string.Empty;
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.ReadingRows.CollectionChanged -= OnReadingRowsChanged;
        }

        viewModel = BindingContext as DeviceDetailViewModel;

        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            viewModel.ReadingRows.CollectionChanged += OnReadingRowsChanged;
        }

        RefreshReadings();
        ApplyDrawableColors();
        UpdateCharts();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DeviceDetailViewModel.ChartSeries):
            case nameof(DeviceDetailViewModel.HumidityChartSeries):
                UpdateCharts();
                break;
            case nameof(DeviceDetailViewModel.IsAdvancedMode):
                RefreshReadings();
                break;
            case nameof(DeviceDetailViewModel.ChartReadout):
                UpdateChartReadout();
                break;
            case nameof(DeviceDetailViewModel.Device):
                RefreshReadings();
                break;
        }
    }

    private void OnReadingRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshReadings();

    private void RefreshReadings()
    {
        var readout = viewModel?.ReadingOverview ?? SensorReadout.Empty;

        HeroValue = readout.HeroValue;
        HeroUnit = readout.HeroUnit;
        HeroMoisture = readout.HeroMoisture;
        MiniCells = readout.Cells;
        MetaText = string.Join("  ·  ", readout.Meta);

        OnPropertyChanged(nameof(HeroValue));
        OnPropertyChanged(nameof(HeroUnit));
        OnPropertyChanged(nameof(HeroMoisture));
        OnPropertyChanged(nameof(MiniCells));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(HasMeta));
    }

    private void UpdateCharts()
    {
        chartDrawable.Series = viewModel?.ChartSeries ?? HistoryChartSeries.Empty;
        chartDrawable.ValueLabels = viewModel?.ChartAxis.ValueLabels ?? [];

        TimeAxisGrid.Margin = new Thickness(HistoryChartDrawable.GutterFor(chartDrawable.ValueLabels), 0, 0, 0);
        sparklineDrawable.Series = viewModel?.HumidityChartSeries ?? HistoryChartSeries.Empty;
        ChartView.Invalidate();
        SparklineView.Invalidate();

        OnPropertyChanged(nameof(TimeLabel0));
        OnPropertyChanged(nameof(TimeLabel1));
        OnPropertyChanged(nameof(TimeLabel2));
        OnPropertyChanged(nameof(TimeLabel3));
    }

    private void UpdateChartReadout()
    {
        chartDrawable.ScrubFraction = viewModel?.ChartReadout?.Fraction;
        ChartView.Invalidate();

        OnPropertyChanged(nameof(HasChartReadout));
        OnPropertyChanged(nameof(ChartReadoutValue));
        OnPropertyChanged(nameof(ChartReadoutTime));
    }

    private void OnChartInteraction(object? sender, TouchEventArgs e)
    {
        if (viewModel is null || e.Touches.Length == 0)
        {
            return;
        }

        var axisGutter = HistoryChartDrawable.GutterFor(chartDrawable.ValueLabels);
        var plotWidth = (float)ChartView.Width - axisGutter;
        if (plotWidth <= 0)
        {
            return;
        }

        viewModel.ScrubChart((e.Touches[0].X - axisGutter) / plotWidth);
    }

    private void OnChartInteractionEnded(object? sender, TouchEventArgs e) => viewModel?.ClearChartScrub();

    private void OnChartInteractionCancelled(object? sender, EventArgs e) => viewModel?.ClearChartScrub();

    private void ApplyDrawableColors()
    {
        var mut = ResolveThemeColor("Mut");
        var trace = ResolveThemeColor("Accent");
        var humidity = ResolveThemeColor(nameof(TileTone.Info));

        chartDrawable.Trace = trace;
        chartDrawable.Area = trace.WithAlpha(0.12f);
        chartDrawable.Mut = mut;
        chartDrawable.Live = trace;

        sparklineDrawable.Trace = humidity;
        sparklineDrawable.Area = humidity.WithAlpha(0.10f);
        sparklineDrawable.Live = humidity;
    }

    private static Color ResolveThemeColor(string baseName)
    {
        var themeSuffix = Application.Current?.RequestedTheme == AppTheme.Light ? "Light" : "Dark";
        if (Application.Current?.Resources.TryGetValue(baseName + themeSuffix, out var value) == true && value is Color color)
        {
            return color;
        }

        return Colors.Gray;
    }
}
