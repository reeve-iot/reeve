using System.Collections.Specialized;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class MoveToRoomListTests
{
    private static readonly Guid Lamp = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid Living = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Kitchen = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly Dictionary<string, CanonicalCapabilityStateValue?> SwitchedOn =
        new() { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) };

    private static TypedDeviceSummaryResponse InLiving() =>
        TestData.CreateTypedDeviceSummary(Lamp, Living, "Living room", null, null) with
        {
            AvailabilityDescriptor = TestData.CreateDeviceDetail(Lamp).AvailabilityDescriptor,
            CanonicalState = SwitchedOn,
        };

    private static TypedDeviceDetailResponse InKitchen() =>
        TestData.CreateDeviceDetail(Lamp) with { RoomId = Kitchen, RoomName = "Kitchen", CanonicalState = SwitchedOn };

    private static FakeReeveApiClient Api() => new()
    {
        RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(
        [
            TestData.CreateRoom(Living, "Living room", 1),
            TestData.CreateRoom(Kitchen, "Kitchen", 2),
        ]),
        DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([InLiving()]),
        DeviceHandler = (_, _) => Task.FromResult(InKitchen()),
        UpdateDeviceAssignmentHandler = (id, request, _) =>
            Task.FromResult(new DeviceAssignmentResponse(id, request.RoomId, DateTimeOffset.UnixEpoch)),
    };

    private static async Task<bool> MoveToKitchenAsync(FakeReeveApiClient api, DeviceList list)
    {
        var picker = new MoveToRoomViewModel(api, list);
        picker.Initialize(Lamp, Living);
        var closed = false;
        picker.Closed = () => closed = true;
        await picker.LoadRoomsAsync();

        await picker.MoveToCommand.ExecuteAsync(picker.Rooms.Single(room => room.Id == Kitchen));

        picker.ErrorMessage.Should().BeNull();
        return closed;
    }

    [Fact]
    public async Task The_list_shows_the_new_room_while_an_older_fetch_is_still_running()
    {
        var api = Api();
        var list = TestLists.For(api, new FakeDeviceUpdatesClient());
        await list.GetAsync();
        var older = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>();
        api.DevicesHandler = _ => older.Task;
        var fetch = list.RefreshAsync();

        await MoveToKitchenAsync(api, list);
        var afterMove = list.Current.Find(Lamp)!.Summary;
        older.SetResult([InLiving()]);
        await fetch;

        afterMove.RoomId.Should().Be(Kitchen);
        list.Current.Find(Lamp)!.Summary.RoomId.Should().Be(Kitchen);
        list.Current.Find(Lamp)!.Summary.RoomName.Should().Be("Kitchen");
    }

    [Fact]
    public async Task A_device_the_list_does_not_hold_yet_takes_the_new_room_from_a_running_fetch()
    {
        var api = Api();
        var older = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>();
        api.DevicesHandler = _ => older.Task;
        var list = TestLists.For(api, new FakeDeviceUpdatesClient());
        var fetch = list.GetAsync();

        await MoveToKitchenAsync(api, list);
        older.SetResult([InLiving()]);
        await fetch;

        list.Current.Find(Lamp)!.Summary.RoomId.Should().Be(Kitchen);
    }

    [Fact]
    public async Task The_sheet_closes_without_waiting_for_the_read()
    {
        var api = Api();
        var read = new TaskCompletionSource<TypedDeviceDetailResponse>();
        api.DeviceHandler = (_, _) => read.Task;
        var list = TestLists.For(api, new FakeDeviceUpdatesClient());
        await list.GetAsync();

        var closed = await MoveToKitchenAsync(api, list);

        closed.Should().BeTrue();
        list.Current.Find(Lamp)!.Summary.RoomId.Should().Be(Living);
        read.SetResult(InKitchen());
    }

    [Fact]
    public async Task A_failed_read_after_the_move_still_reports_the_move_as_done()
    {
        var api = Api();
        var reads = 0;
        api.DeviceHandler = (_, _) =>
        {
            reads++;
            return Task.FromException<TypedDeviceDetailResponse>(new HttpRequestException("offline"));
        };

        var closed = await MoveToKitchenAsync(api, TestLists.For(api, new FakeDeviceUpdatesClient()));

        reads.Should().Be(1);
        closed.Should().BeTrue();
    }

    [Fact]
    public async Task Devices_regroups_and_recounts_its_rooms_after_a_move()
    {
        var api = Api();
        var updates = new FakeDeviceUpdatesClient();
        var list = TestLists.For(api, updates);
        var devices = new HomeViewModel(api, list, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await devices.RefreshAsync(CancellationToken.None);
        var actions = new List<NotifyCollectionChangedAction>();
        devices.VisibleDevices.CollectionChanged += (_, e) => actions.Add(e.Action);

        await MoveToKitchenAsync(api, list);

        actions.Should().Contain(NotifyCollectionChangedAction.Reset);
        devices.VisibleDevices.Should().ContainSingle().Which.RoomId.Should().Be(Kitchen);
        devices.RoomOptions.Select(option => option.Label)
            .Should().Equal("All rooms", "Kitchen (1)", "Living room (0)");
    }

    [Fact]
    public async Task Devices_refilters_and_recounts_when_the_moved_device_was_filtered_out()
    {
        var api = Api();
        var updates = new FakeDeviceUpdatesClient();
        var list = TestLists.For(api, updates);
        var devices = new HomeViewModel(api, list, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await devices.RefreshAsync(CancellationToken.None);
        devices.SelectedRoomId = Kitchen.ToString();
        devices.VisibleDevices.Should().BeEmpty();

        await MoveToKitchenAsync(api, list);

        devices.VisibleDevices.Should().ContainSingle();
        devices.RoomOptions.Select(option => option.Label)
            .Should().Equal("All rooms", "Kitchen (1)", "Living room (0)");
    }

    [Fact]
    public async Task The_open_sheet_shows_and_opens_the_new_room_when_the_read_fails()
    {
        var api = Api();
        api.DeviceHandler = (_, _) => Task.FromResult(InKitchen() with { RoomId = Living, RoomName = "Living room" });
        var navigator = new FakeNavigator();
        using var sheet = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), navigator, new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sheet.LoadAsync(Lamp);
        api.DeviceHandler = (_, _) => Task.FromException<TypedDeviceDetailResponse>(new HttpRequestException("offline"));

        await MoveToKitchenAsync(sheet, api);

        sheet.Header!.RoomValue.Should().Be("Kitchen");
        sheet.Header.RestOfRoomText.Should().Be("Rest of Kitchen");
        await sheet.OpenRoomCommand.ExecuteAsync(null);
        navigator.LastRoomId.Should().Be(Kitchen);
    }

    [Fact]
    public async Task A_read_of_the_sheet_sent_before_the_move_does_not_bring_the_old_room_back()
    {
        var api = Api();
        var old = InKitchen() with { RoomId = Living, RoomName = "Living room" };
        api.DeviceHandler = (_, _) => Task.FromResult(old);
        using var sheet = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sheet.LoadAsync(Lamp);
        var late = new TaskCompletionSource<TypedDeviceDetailResponse>();
        api.DeviceHandler = (_, _) => late.Task;
        var load = sheet.LoadAsync(Lamp);
        api.DeviceHandler = (_, _) => Task.FromResult(InKitchen());

        await MoveToKitchenAsync(sheet, api);
        late.SetResult(old);
        await load;

        sheet.Header!.RoomValue.Should().Be("Kitchen");
    }

    private static async Task MoveToKitchenAsync(DeviceDetailViewModel sheet, FakeReeveApiClient api)
    {
        var picker = sheet.RoomPickerFor(sheet.Device!, TestLists.For(api, new FakeDeviceUpdatesClient()));
        await picker.LoadRoomsAsync();
        await picker.MoveToCommand.ExecuteAsync(picker.Rooms.Single(room => room.Id == Kitchen));
    }

    [Fact]
    public async Task A_device_a_completed_list_lacks_is_read_into_it_after_the_move()
    {
        var api = Api();
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);
        var list = TestLists.For(api, new FakeDeviceUpdatesClient());
        await list.GetAsync();
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [InLiving() with { RoomId = Kitchen, RoomName = "Kitchen" }]);

        await MoveToKitchenAsync(api, list);

        list.Current.Find(Lamp)!.Summary.RoomId.Should().Be(Kitchen);
    }

    [Fact]
    public async Task A_fetch_sent_before_the_device_joined_is_followed_by_another()
    {
        var api = Api();
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);
        var list = TestLists.For(api, new FakeDeviceUpdatesClient());
        await list.GetAsync();
        var older = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>();
        api.DevicesHandler = _ => older.Task;
        var fetch = list.RefreshAsync();
        await MoveToKitchenAsync(api, list);
        var again = new TaskCompletionSource();
        list.Changed += _ =>
        {
            if (list.Current.Find(Lamp) is not null)
            {
                again.TrySetResult();
            }
        };
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([InLiving()]);

        older.SetResult([]);
        await fetch;
        await again.Task.WaitAsync(TimeSpan.FromSeconds(10));

        list.Current.Find(Lamp).Should().NotBeNull();
    }

    [Fact]
    public async Task No_list_is_asked_for_when_the_move_ends_after_sign_out()
    {
        var api = Api();
        var lists = 0;
        api.DevicesHandler = _ =>
        {
            lists++;
            return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);
        };
        var read = new TaskCompletionSource<TypedDeviceDetailResponse>();
        api.DeviceHandler = (_, _) => read.Task;
        var list = TestLists.For(api, new FakeDeviceUpdatesClient());
        await list.GetAsync();
        await MoveToKitchenAsync(api, list);

        list.Forget();
        read.SetResult(InKitchen());

        lists.Should().Be(1);
    }

    [Fact]
    public async Task A_room_the_tabs_have_not_loaded_keeps_the_device_in_a_section_without_loading_again()
    {
        var api = Api();
        var roomReads = 0;
        api.RoomsHandler = _ =>
        {
            roomReads++;
            return Task.FromResult<IReadOnlyCollection<RoomResponse>>([TestData.CreateRoom(Living, "Living room", 1)]);
        };
        var updates = new FakeDeviceUpdatesClient();
        var list = TestLists.For(api, updates);
        var devices = new HomeViewModel(api, list, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await devices.RefreshAsync(CancellationToken.None);
        var home = new HomeDashboardViewModel(api, list, new FakeOfflineCacheStore(), updates, new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(api));
        await home.InitializeAsync();
        var readsBefore = roomReads;

        api.DeviceHandler = (_, _) => Task.FromResult(InKitchen());
        await list.ReadDeviceAsync(Lamp);

        var sections = DeviceSectioning.Project(devices.VisibleDevices, devices.Rooms, DateTimeOffset.UtcNow, Kitchen);
        sections.Should().ContainSingle().Which.Header.Should().Be("Kitchen");
        sections[0].Tiles.Should().ContainSingle();
        home.Rooms.Single(row => row.RoomId == Kitchen).OnLabel.Should().Be("1 light on");
        roomReads.Should().Be(readsBefore);
    }

    [Fact]
    public async Task No_room_as_the_target_empties_the_sheet_room_and_puts_the_device_under_not_in_a_room()
    {
        var api = Api();
        api.DeviceHandler = (_, _) => Task.FromResult(InKitchen() with { RoomId = Living, RoomName = "Living room" });
        var updates = new FakeDeviceUpdatesClient();
        var list = TestLists.For(api, updates);
        var devices = new HomeViewModel(api, list, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await devices.RefreshAsync(CancellationToken.None);
        using var sheet = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sheet.LoadAsync(Lamp);
        api.DeviceHandler = (_, _) => Task.FromResult(InKitchen() with { RoomId = null, RoomName = null });
        var picker = sheet.RoomPickerFor(sheet.Device!, list);
        await picker.LoadRoomsAsync();

        await picker.MoveToCommand.ExecuteAsync(picker.Rooms.Single(room => room.Id is null));

        sheet.Header!.RoomValue.Should().Be("Not in a room");
        sheet.Header.RestOfRoomText.Should().BeEmpty();
        var section = DeviceSectioning.Project(devices.VisibleDevices, devices.Rooms, DateTimeOffset.UtcNow)
            .Single(candidate => candidate.Tiles.Count > 0);
        section.Header.Should().Be(DeviceSectioning.NotInARoom);
    }

    [Fact]
    public async Task Home_recounts_its_rooms_after_a_move()
    {
        var api = Api();
        var updates = new FakeDeviceUpdatesClient();
        var list = TestLists.For(api, updates);
        var home = new HomeDashboardViewModel(api, list, new FakeOfflineCacheStore(), updates, new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(api));
        await home.InitializeAsync();
        home.Rooms.Single(row => row.RoomId == Living).OnLabel.Should().Be("1 light on");

        await MoveToKitchenAsync(api, list);

        home.Rooms.Single(row => row.RoomId == Living).OnLabel.Should().BeEmpty();
        home.Rooms.Single(row => row.RoomId == Kitchen).OnLabel.Should().Be("1 light on");
    }
}
