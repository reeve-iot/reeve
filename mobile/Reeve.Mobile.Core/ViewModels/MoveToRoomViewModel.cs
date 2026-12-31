using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class RoomOption : ObservableObject
{
    public RoomOption(Guid? id, string name)
    {
        Id = id;
        Name = name;
    }

    public Guid? Id { get; }

    public string Name { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public partial class MoveToRoomViewModel : ObservableObject
{
    private readonly IReeveApiClient apiClient;
    private readonly DeviceList deviceList;
    private Guid deviceId;

    public MoveToRoomViewModel(IReeveApiClient apiClient, DeviceList deviceList)
    {
        this.apiClient = apiClient;
        this.deviceList = deviceList;
    }

    public ObservableCollection<RoomOption> Rooms { get; } = [];

    [ObservableProperty]
    public partial Guid? SelectedRoomId { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }
    public Action? Closed { get; set; }

    public Action<Guid?, string?>? Moved { get; set; }

    public void Initialize(Guid deviceId, Guid? currentRoomId)
    {
        this.deviceId = deviceId;
        SelectedRoomId = currentRoomId;
    }

    public async Task LoadRoomsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var rooms = await apiClient.GetRoomsAsync(cancellationToken).ConfigureAwait(false);

            Rooms.Clear();
            Rooms.Add(new RoomOption(null, "No room") { IsSelected = SelectedRoomId is null });
            foreach (var room in rooms.OrderBy(r => r.SortOrder).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                Rooms.Add(new RoomOption(room.Id, room.Name) { IsSelected = room.Id == SelectedRoomId });
            }
        }
        catch
        {
            ErrorMessage = "Couldn't load rooms. Please try again.";
        }
    }

    [RelayCommand]
    private async Task MoveToAsync(RoomOption? target)
    {
        if (target is null || IsBusy)
        {
            return;
        }

        var previousRoomId = SelectedRoomId;
        ErrorMessage = null;

        ApplySelection(target.Id);
        IsBusy = true;

        try
        {
            var response = await apiClient
                .UpdateDeviceAssignmentAsync(deviceId, new UpdateDeviceAssignmentRequest(target.Id))
                .ConfigureAwait(false);

            ApplySelection(response.RoomId);
            Moved?.Invoke(response.RoomId, Rooms.FirstOrDefault(room => room.Id is not null && room.Id == response.RoomId)?.Name);
            _ = ReadMovedDeviceAsync(response.DeviceId);
            Closed?.Invoke();
        }
        catch
        {
            ApplySelection(previousRoomId);
            ErrorMessage = "Couldn't move this device. Please try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReadMovedDeviceAsync(Guid movedDeviceId)
    {
        try
        {
            await deviceList.ReadDeviceAsync(movedDeviceId).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            for (var attempt = 0; attempt < 2 && IsMissingFromList(movedDeviceId); attempt++)
            {
                await deviceList.RefreshAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private bool IsMissingFromList(Guid movedDeviceId) =>
        deviceList.Current is DeviceListSnapshot.Answered answered && answered.Find(movedDeviceId) is null;

    private void ApplySelection(Guid? roomId)
    {
        SelectedRoomId = roomId;
        foreach (var room in Rooms)
        {
            room.IsSelected = room.Id == roomId;
        }
    }
}
