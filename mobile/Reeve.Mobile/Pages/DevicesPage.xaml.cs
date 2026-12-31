using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.ViewModels;
using System.Windows.Input;

namespace Reeve.Mobile.Pages;

public partial class DevicesPage : ContentPage
{
    private readonly HomeViewModel viewModel;

    public ObservableCollection<RoomChip> RoomChips { get; } = [];

    public ObservableCollection<DeviceTileGroup> SectionGroups { get; } = [];

    public ICommand SelectRoomCommand { get; }

    public ICommand OpenTileCommand { get; }

    public ICommand ToggleTileCommand { get; }

    public ICommand ClearSearchCommand { get; }

    private bool isSearchEmptyState;

    public bool IsSearchEmptyState
    {
        get => isSearchEmptyState;
        private set => SetField(ref isSearchEmptyState, value);
    }

    private string searchEmptyLine1 = string.Empty;

    public string SearchEmptyLine1
    {
        get => searchEmptyLine1;
        private set => SetField(ref searchEmptyLine1, value);
    }

    private string offlineAsOf = "—";

    public string OfflineAsOf
    {
        get => offlineAsOf;
        private set => SetField(ref offlineAsOf, value);
    }

    public DevicesPage(HomeViewModel viewModel)
    {
        InitializeComponent();
        this.viewModel = viewModel;
        BindingContext = viewModel;

        SelectRoomCommand = new Command<string?>(OnSelectRoom);
        OpenTileCommand = new Command<object?>(OnOpenTile);
        ToggleTileCommand = new Command<object?>(OnToggleTile);
        ClearSearchCommand = new Command(() => viewModel.SearchText = string.Empty);

        viewModel.VisibleDevices.CollectionChanged += OnVisibleDevicesChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnSelectRoom(string? roomIdValue)
    {
        viewModel.SelectedRoomId = string.IsNullOrWhiteSpace(roomIdValue) ? null : roomIdValue;
    }

    private void OnOpenTile(object? routeParameter)
    {
        if (routeParameter is not Guid deviceId)
        {
            return;
        }

        var device = viewModel.AllDevices().FirstOrDefault(d => d.Id == deviceId);
        if (device is not null && viewModel.OpenDeviceCommand.CanExecute(device))
        {
            viewModel.OpenDeviceCommand.Execute(device);
        }
    }

    private async void OnToggleTile(object? routeParameter)
    {
        if (routeParameter is not Guid deviceId)
        {
            return;
        }

        try
        {
            await viewModel.ToggleDeviceAsync(deviceId);
        }
        catch (Exception)
        {
        }
    }

    private void OnVisibleDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Replace
            && e.OldItems?.Count == 1 && e.OldItems[0] is TypedDeviceSummaryResponse previous
            && e.NewItems?.Count == 1 && e.NewItems[0] is TypedDeviceSummaryResponse updated
            && DeviceGroupPatcher.TryPatch(
                SectionGroups,
                previous,
                updated,
                DateTimeOffset.UtcNow))
        {
            return;
        }

        Rebuild(preserveChips: e.Action == NotifyCollectionChangedAction.Replace);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HomeViewModel.SelectedRoomId)
            or nameof(HomeViewModel.SearchText)
            or nameof(HomeViewModel.IsUsingOfflineData))
        {
            Rebuild();
        }
    }

    private void Rebuild(bool preserveChips = false)
    {
        var rooms = viewModel.Rooms;
        var allDevices = viewModel.AllDevices();
        var counts = HouseholdCounts.From(allDevices, rooms);

        var capturedAt = allDevices
            .Select(d => d.CapturedAtUtc)
            .Where(t => t is not null)
            .Select(t => t!.Value)
            .DefaultIfEmpty(DateTimeOffset.Now)
            .Max();
        OfflineAsOf = capturedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

        if (!preserveChips)
        {
            RebuildChips(counts);
        }

        Guid? selectedRoom = Guid.TryParse(viewModel.SelectedRoomId, out var parsed) ? parsed : null;
        var sections = DeviceSectioning.Project(viewModel.VisibleDevices, rooms, DateTimeOffset.UtcNow, selectedRoom);

        var searching = !string.IsNullOrWhiteSpace(viewModel.SearchText);
        IsSearchEmptyState = searching && viewModel.VisibleDevices.Count == 0;
        SearchEmptyLine1 = searching ? $"Nothing matches \"{viewModel.SearchText}\"." : string.Empty;

        SectionGroups.Clear();
        foreach (var section in sections)
        {
            SectionGroups.Add(DeviceTileGroup.From(section));
        }
    }

    private void RebuildChips(HouseholdCounts counts)
    {
        RoomChips.Clear();
        foreach (var chip in RoomChipProjection.Build(counts, viewModel.SelectedRoomId))
        {
            RoomChips.Add(chip);
        }

        RoomChipRow.ScrollToItem(item => item is RoomChip { IsSelected: true });
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            OnPropertyChanged(name);
        }
    }
}
