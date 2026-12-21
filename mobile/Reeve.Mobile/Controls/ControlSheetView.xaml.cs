using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;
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

    private const double VesselHeight = 296;

    private const double ClipWidth = 100000;

    public double NumeralBaseline => 0.5;

    public string NumeralText { get; private set; } = "0";

    public Geometry NumeralClip { get; private set; } =
        new RectangleGeometry(new Rect(0, VesselHeight, ClipWidth, 0));

    public bool ShowTemperatureDial => VesselRow?.Unit is "celsius" or "fahrenheit" or "kelvin";

    public bool ShowVessel => !ShowTemperatureDial;

    public string HintText { get; private set; } = "Level";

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

        RecomputeNumeral();
        RecomputeControls();
    }

    private double panStartLevel;
    private bool panning;

    private async void OnVesselPan(object? sender, PanUpdatedEventArgs e)
    {
        if (viewModel is null || VesselRow is not { IsControllable: true })
        {
            return;
        }

        switch (e.StatusType)
        {
            case GestureStatus.Started:
                BeginVesselPan();
                break;

            case GestureStatus.Running:
                if (!panning)
                {
                    BeginVesselPan();
                }

                await viewModel.SetLevelContinuousCommand.ExecuteAsync(
                    VesselFill.FractionForPan(panStartLevel, e.TotalY, VesselHeight));
                break;

            case GestureStatus.Completed:
                panning = false;
                await viewModel.CommitLevelCommand.ExecuteAsync(null);
                break;

            case GestureStatus.Canceled:
                panning = false;
                break;
        }
    }

    private void BeginVesselPan()
    {
        panStartLevel = viewModel?.Level ?? 0;
        panning = true;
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
        if (e.PropertyName == nameof(DeviceDetailViewModel.Level))
        {
            RecomputeNumeral();
        }
    }

    private void RecomputeNumeral()
    {
        var level = Math.Clamp(viewModel?.Level ?? 0, 0, 1);
        NumeralText = FormatNumeral(level, VesselRow);

        var (top, height) = VesselFill.SubmergedBand(level, VesselHeight);
        NumeralClip = new RectangleGeometry(new Rect(0, top, ClipWidth, height));

        OnPropertyChanged(nameof(NumeralText));
        OnPropertyChanged(nameof(NumeralClip));
    }

    private static string FormatNumeral(double level, NumberControlRow? row)
    {
        if (row is null)
        {
            return Math.Round(level * 100).ToString("0", CultureInfo.CurrentCulture);
        }

        var span = row.Maximum - row.Minimum;
        var value = row.Minimum + (level * span);
        return span >= 50
            ? value.ToString("0", CultureInfo.CurrentCulture)
            : value.ToString("0.#", CultureInfo.CurrentCulture);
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

        HintText = VesselCaption.Describe(sheet?.Vessel);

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
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(ShowTemperatureDial));
        OnPropertyChanged(nameof(ShowVessel));
        OnPropertyChanged(nameof(HasPrimary));
        OnPropertyChanged(nameof(PrimaryButtonText));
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

    private async void OnToggleRowTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is not null &&
                sender is BindableObject { BindingContext: ToggleControlRow row })
            {
                await viewModel.PressToggleAsync(row);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control toggle failed: {exception.Message}");
        }
    }

    private async void OnNumberStepDown(object? sender, TappedEventArgs e) => await StepNumberAsync(sender, -1);

    private async void OnNumberStepUp(object? sender, TappedEventArgs e) => await StepNumberAsync(sender, +1);

    private async Task StepNumberAsync(object? sender, int direction)
    {
        try
        {
            if (viewModel is not null &&
                sender is BindableObject { BindingContext: NumberControlRow row })
            {
                await viewModel.StepNumberAsync(row, direction);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control step failed: {exception.Message}");
        }
    }

    private async void OnEnumOptionTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is null ||
                sender is not Element { BindingContext: EnumControlRow.EnumOption option } element)
            {
                return;
            }

            for (var parent = element.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent.BindingContext is EnumControlRow row)
                {
                    await viewModel.PressEnumOptionAsync(row, option.Token);
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control option failed: {exception.Message}");
        }
    }
}
