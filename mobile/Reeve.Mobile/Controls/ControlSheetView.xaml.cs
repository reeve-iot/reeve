using System.Collections.Specialized;
using System.ComponentModel;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

public partial class ControlSheetView : ContentView
{
    private static readonly IReadOnlyList<DeviceControlRow> NoRows = Array.Empty<DeviceControlRow>();

    private DeviceDetailViewModel? viewModel;

    public ControlSheetView()
    {
        InitializeComponent();
    }

    public string LevelText { get; private set; } = string.Empty;

    public string LevelLabel { get; private set; } = string.Empty;

    public bool HasVessel => VesselRow is not null;

    public bool ShowTemperatureDial => VesselRow?.Unit is "celsius" or "fahrenheit" or "kelvin";

    public bool ShowSlider => HasVessel && !ShowTemperatureDial;

    public string PrimaryButtonText { get; private set; } = "Apply";

    public bool HasPrimary { get; private set; }

    public IReadOnlyList<DeviceControlRow> OtherRows { get; private set; } = NoRows;

    public bool HasOtherRows { get; private set; }

    public bool HasColor { get; private set; }

    public ColorControlRow? ColorRow { get; private set; }

    private ControlSheetRows? SheetRows => viewModel?.SheetRows;

    private NumberControlRow? VesselRow => SheetRows?.Vessel;

    private ColorControlRow? ControllableColorRow => SheetRows?.Colour;

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.ControlRows.CollectionChanged -= OnControlRowsChanged;
            viewModel.ReadingRows.CollectionChanged -= OnControlRowsChanged;
        }

        viewModel = BindingContext as DeviceDetailViewModel;

        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            viewModel.ControlRows.CollectionChanged += OnControlRowsChanged;
            viewModel.ReadingRows.CollectionChanged += OnControlRowsChanged;
        }

        RecomputeControls();
    }

    private bool draggingLevel;
    private bool showingLevel;

    private void OnLevelDragStarted(object? sender, EventArgs e) => draggingLevel = true;

    private async void OnLevelSliderChanged(object? sender, ValueChangedEventArgs e)
    {
        if (showingLevel || viewModel is null)
        {
            return;
        }

        if (draggingLevel)
        {
            await viewModel.SetLevelContinuousCommand.ExecuteAsync(e.NewValue);
        }
        else
        {
            await viewModel.SetLevelStepCommand.ExecuteAsync(new LevelStop(e.NewValue, string.Empty));
            ShowLevel();
        }
    }

    private async void OnLevelDragCompleted(object? sender, EventArgs e)
    {
        draggingLevel = false;
        if (viewModel is null)
        {
            return;
        }

        viewModel.Level = LevelBar.Value;
        await viewModel.CommitLevelCommand.ExecuteAsync(null);
    }

    private bool recomputePending;

    private void OnControlRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (recomputePending)
        {
            return;
        }

        if (Dispatcher is null)
        {
            RecomputeControls();
            return;
        }

        recomputePending = true;
        Dispatcher.Dispatch(() =>
        {
            recomputePending = false;
            RecomputeControls();
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceDetailViewModel.Level) or nameof(DeviceDetailViewModel.LevelStops))
        {
            ShowLevel();
        }
    }

    private void ShowLevel()
    {
        if (!draggingLevel)
        {
            showingLevel = true;
            LevelBar.Value = viewModel?.Level ?? 0;
            showingLevel = false;
        }

        LevelText = LevelReadout.Describe(LevelBar.Value, VesselRow);
        OnPropertyChanged(nameof(LevelText));
    }

    private void RecomputeControls()
    {
        try
        {
            ComputeControls();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control sheet recompute failed: {exception.Message}");
            HasPrimary = false;
            PrimaryButtonText = string.Empty;
            OnPropertyChanged(nameof(HasPrimary));
            OnPropertyChanged(nameof(PrimaryButtonText));
        }
    }

    private void ComputeControls()
    {
        var sheet = SheetRows;
        OtherRows = sheet?.Others ?? NoRows;
        HasOtherRows = OtherRows.Count > 0;

        ColorRow = sheet?.Colour;
        HasColor = ColorRow is not null;

        LevelLabel = sheet?.Vessel?.Label ?? string.Empty;

        HasPrimary = sheet?.Primary is not null;
        PrimaryButtonText = sheet?.Primary switch
        {
            ToggleControlRow t => t.IsOn ? "Turn off" : "Turn on",
            NumberControlRow n => $"Apply {n.Label}",
            _ => "Apply",
        };

        OnPropertyChanged(nameof(OtherRows));
        OnPropertyChanged(nameof(HasOtherRows));
        OnPropertyChanged(nameof(HasColor));
        OnPropertyChanged(nameof(ColorRow));
        OnPropertyChanged(nameof(LevelLabel));
        OnPropertyChanged(nameof(ShowTemperatureDial));
        OnPropertyChanged(nameof(HasVessel));
        OnPropertyChanged(nameof(ShowSlider));
        OnPropertyChanged(nameof(HasPrimary));
        OnPropertyChanged(nameof(PrimaryButtonText));

        ShowLevel();
    }

    private async void OnPrimaryPressed(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is null || SheetRows?.Primary is not { } row)
            {
                return;
            }

            if (row is ToggleControlRow toggle)
            {
                await viewModel.PressToggleAsync(toggle);
            }
            else
            {
                await viewModel.CommitLevelCommand.ExecuteAsync(null);
            }

            RecomputeControls();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control press failed: {exception.Message}");
        }
    }
}
