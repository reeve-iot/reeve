using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Layouts;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

public partial class OutletSheetView : ContentView
{
    private static readonly IReadOnlyList<ToggleControlRow> NoGangs = Array.Empty<ToggleControlRow>();

    private static readonly string[] PowerKeys = ["outlet.power.power", "outlet.power.energy"];

    private DeviceDetailViewModel? viewModel;
    private ChannelControlRow? channel;
    private IReadOnlyList<ToggleControlRow> watchedGangs = NoGangs;

    public OutletSheetView()
    {
        InitializeComponent();
    }

    public IReadOnlyList<ToggleControlRow> Gangs => channel?.Gangs ?? NoGangs;

    public TileTone OnTone { get; private set; } = TileTone.Ok;

    public Geometry? GangIcon { get; private set; }

    public FlexBasis GangBasis => new(Gangs.Count == 1 ? 1f : 0.485f, isRelative: true);

    private int ControllableCount => channel?.ControllableGangCount ?? 0;

    public string TurnOffText => viewModel?.TurnAllOffText ?? string.Empty;

    public bool HasTurnOff => viewModel?.HasTurnAllOff == true;

    public string Hint => ChannelSheetCopy.Hint(ControllableCount) ?? string.Empty;

    public bool HasHint => Hint.Length > 0;

    public string NumberingNote { get; private set; } = string.Empty;

    public bool HasNumberingNote => NumberingNote.Length > 0;

    public IReadOnlyList<PowerCell> PowerCells { get; private set; } = Array.Empty<PowerCell>();

    public IReadOnlyList<DeviceControlRow> MemberRows { get; private set; } = Array.Empty<DeviceControlRow>();

    public bool HasMemberRows => MemberRows.Count > 0;

    public sealed record PowerCell(string Value, string Label);

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (viewModel is not null)
        {
            viewModel.ControlRows.CollectionChanged -= OnControlRowsChanged;
            viewModel.ReadingRows.CollectionChanged -= OnReadingRowsChanged;
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        viewModel = BindingContext as DeviceDetailViewModel;

        if (viewModel is not null)
        {
            viewModel.ControlRows.CollectionChanged += OnControlRowsChanged;
            viewModel.ReadingRows.CollectionChanged += OnReadingRowsChanged;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        ResolveChannel();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceDetailViewModel.Header) or nameof(DeviceDetailViewModel.IsAdvancedMode))
        {
            RecomputeLook();
            RaiseTurnOff();
        }
    }

    private void OnGangPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToggleControlRow.IsOn))
        {
            RaiseTurnOff();
        }
    }

    private void RaiseTurnOff()
    {
        OnPropertyChanged(nameof(TurnOffText));
        OnPropertyChanged(nameof(HasTurnOff));
    }

    private void OnControlRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ResolveChannel();

    private void OnReadingRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RecomputePowerCells();
        RecomputeMemberRows();
    }

    private void RecomputeMemberRows()
    {
        MemberRows = viewModel is null ? Array.Empty<DeviceControlRow>() : ChannelMemberRows.From(viewModel.ControlRows, viewModel.ReadingRows);
        OnPropertyChanged(nameof(MemberRows));
        OnPropertyChanged(nameof(HasMemberRows));
    }

    private void ResolveChannel()
    {
        channel = viewModel?.ControlRows.OfType<ChannelControlRow>().FirstOrDefault();

        foreach (var gang in watchedGangs)
        {
            gang.PropertyChanged -= OnGangPropertyChanged;
        }

        watchedGangs = channel?.Gangs ?? NoGangs;
        foreach (var gang in watchedGangs)
        {
            gang.PropertyChanged += OnGangPropertyChanged;
        }

        OnPropertyChanged(nameof(Gangs));
        OnPropertyChanged(nameof(GangBasis));
        RaiseTurnOff();
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(HasHint));
        RecomputeLook();
        RecomputePowerCells();
        RecomputeMemberRows();
    }

    private void RecomputeLook()
    {
        var header = viewModel?.Header;
        OnTone = header?.OnTone ?? TileTone.Ok;
        GangIcon = SheetIconLookup.Find(header?.IconKey);
        NumberingNote = viewModel?.IsAdvancedMode == true
            ? ChannelSheetCopy.NumberingNote(Gangs.Count, channel?.HasFallbackNames == true) ?? string.Empty
            : string.Empty;

        OnPropertyChanged(nameof(OnTone));
        OnPropertyChanged(nameof(GangIcon));
        OnPropertyChanged(nameof(NumberingNote));
        OnPropertyChanged(nameof(HasNumberingNote));
    }

    private void RecomputePowerCells()
    {
        var readings = viewModel?.ReadingRows.OfType<ReadingControlRow>().ToList();
        if (readings is null || readings.Count == 0)
        {
            PowerCells = Array.Empty<PowerCell>();
            OnPropertyChanged(nameof(PowerCells));
            return;
        }

        var cells = new List<PowerCell>(2);
        foreach (var key in PowerKeys)
        {
            var row = readings.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
            if (row is not null)
            {
                cells.Add(new PowerCell(row.ValueDisplay, row.Label));
            }
        }

        PowerCells = cells;
        OnPropertyChanged(nameof(PowerCells));
    }

    private async void OnGangBandTapped(object? sender, TappedEventArgs e)
    {
        if (viewModel is null ||
            sender is not BindableObject { BindingContext: ToggleControlRow { IsControllable: true } gang })
        {
            return;
        }

        await viewModel.PressToggleAsync(gang);
    }
}
