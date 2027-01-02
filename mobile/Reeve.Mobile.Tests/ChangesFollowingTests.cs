using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class ChangesFollowingTests
{
    private static readonly Guid First = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Second = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Kitchen = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    [Fact]
    public async Task Changes_of_one_moment_reach_subscribers_as_one()
    {
        var rig = await HubRig.StartAsync();

        rig.Connection.RaiseJson("changed", $$"""{"kind":"Device","ids":["{{First}}"]}""");
        rig.Connection.RaiseJson("changed", $$"""{"kind":"Device","ids":["{{Second}}"]}""");
        rig.Connection.RaiseJson("changed", """{"kind":"Room"}""");
        rig.Changes.Should().BeEmpty();
        rig.Clock.Advance(DeviceUpdatesClient.ChangeCollectWindow);

        var changes = rig.Changes.Should().ContainSingle().Subject;
        changes.Of(ChangeKind.Device).Should().BeOfType<ChangedObjects.Some>()
            .Which.Ids.Should().BeEquivalentTo([First, Second]);
        changes.Of(ChangeKind.Room).Should().BeOfType<ChangedObjects.All>();
        changes.Of(ChangeKind.Scene).Should().BeOfType<ChangedObjects.None>();
    }

    [Fact]
    public async Task A_kind_this_build_does_not_know_says_nothing()
    {
        var rig = await HubRig.StartAsync();

        rig.Connection.RaiseJson("changed", """{"kind":"Hologram"}""");
        rig.Clock.Advance(DeviceUpdatesClient.ChangeCollectWindow);

        rig.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task Missed_changes_resynchronise_at_once_and_refresh_the_lists_within_the_spread()
    {
        var rig = await HubRig.StartAsync();
        var held = rig.Client.UnbrokenStream;
        var resynchronised = 0;
        var refreshes = 0;
        rig.Client.Resynchronised += () => resynchronised++;
        rig.Client.ListRefreshDue += () => refreshes++;

        rig.Connection.Raise("changesMissed");

        resynchronised.Should().Be(1);
        refreshes.Should().Be(0);
        rig.Client.UnbrokenStream.Should().NotBeSameAs(held);
        rig.Clock.Advance(DeviceUpdatesClient.ListRefreshSpread);
        refreshes.Should().Be(1);
    }

    [Fact]
    public async Task A_changed_device_is_read_by_its_id_and_the_list_is_not()
    {
        var rig = await ListRig.LoadedAsync(First, Second);
        rig.Names[First] = "Reading lamp";

        rig.Updates.RaiseDeviceChanged(First);

        rig.DeviceReads.Should().Equal(First);
        rig.ListReads.Should().Be(1);
        rig.List.Current.Find(First)!.Summary.FriendlyName.Should().Be("Reading lamp");
    }

    [Fact]
    public async Task A_new_device_appears()
    {
        var rig = await ListRig.LoadedAsync(First);
        rig.Ids.Add(Second);

        rig.Updates.RaiseDeviceChanged(Second);

        rig.ListReads.Should().Be(2);
        rig.List.Current.Find(Second).Should().NotBeNull();
    }

    [Fact]
    public async Task A_removed_device_goes_when_the_change_names_nothing()
    {
        var rig = await ListRig.LoadedAsync(First, Second);
        rig.Ids.Remove(Second);

        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Device));

        rig.ListReads.Should().Be(2);
        rig.List.Current.Find(Second).Should().BeNull();
    }

    [Fact]
    public async Task A_device_that_answers_not_found_goes()
    {
        var rig = await ListRig.LoadedAsync(First, Second);
        rig.Ids.Remove(Second);

        rig.Updates.RaiseDeviceChanged(Second);

        rig.List.Current.Find(Second).Should().BeNull();
        rig.ListReads.Should().Be(2);
    }

    [Fact]
    public async Task Many_changed_devices_make_one_list_read()
    {
        var ids = Enumerable.Range(0, DeviceList.MostReadOneByOne + 1).Select(_ => Guid.NewGuid()).ToArray();
        var rig = await ListRig.LoadedAsync(ids);

        rig.Updates.RaiseDeviceChanged(ids);

        rig.DeviceReads.Should().BeEmpty();
        rig.ListReads.Should().Be(2);
    }

    [Fact]
    public async Task A_changed_room_reads_the_list_once()
    {
        var rig = await ListRig.LoadedAsync(First);

        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Room, [Kitchen]));

        rig.ListReads.Should().Be(2);
    }

    [Fact]
    public async Task A_change_of_the_users_own_access_reads_the_list_and_of_another_users_does_not()
    {
        var rig = await ListRig.LoadedAsync(First);

        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Access, [Guid.NewGuid()]));
        rig.ListReads.Should().Be(1);

        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Access, [TestData.DefaultUser.Id]));
        rig.ListReads.Should().Be(2);
    }

    [Fact]
    public async Task Changes_while_the_list_is_being_read_make_one_more_read()
    {
        var rig = await ListRig.LoadedAsync(First);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Gate = answer.Task;
        var second = rig.List.RefreshAsync();

        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Device));
        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Room));
        rig.ListReads.Should().Be(2);
        rig.Gate = Task.CompletedTask;
        answer.SetResult();
        await second;
        await rig.List.GetAsync();

        rig.ListReads.Should().Be(3);
    }

    [Fact]
    public void A_change_reads_nothing_while_no_list_is_held()
    {
        var rig = new ListRig([First]);

        rig.Updates.RaiseDeviceChanged(First);
        rig.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Device));

        rig.ListReads.Should().Be(0);
        rig.DeviceReads.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_sheet_reads_its_changed_device_and_keeps_what_was_typed()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        var text = sheet.Sut.ControlRows.OfType<TextControlRow>().Single();
        text.Value = "candle fli";
        sheet.Name = "Reading lamp";

        sheet.Updates.RaiseDeviceChanged(First);

        sheet.Reads.Should().Be(2);
        sheet.Sut.Device!.FriendlyName.Should().Be("Reading lamp");
        sheet.Sut.ControlRows.OfType<TextControlRow>().Single().Value.Should().Be("candle fli");
    }

    [Fact]
    public async Task A_rebuilt_sheet_keeps_what_was_typed()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Sut.ControlRows.OfType<TextControlRow>().Single().Value = "candle fli";
        sheet.PowerLabel = "Mains";

        sheet.Updates.RaiseDeviceChanged(First);

        sheet.Sut.ControlRows.OfType<ToggleControlRow>().Single().Label.Should().Be("Mains");
        sheet.Sut.ControlRows.OfType<TextControlRow>().Single().Value.Should().Be("candle fli");
    }

    [Fact]
    public async Task A_rebuilt_sheet_keeps_a_typed_number_and_a_picked_colour()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Sut.ControlRows.OfType<NumberControlRow>().Single().Draft = "12";
        sheet.Sut.ControlRows.OfType<ColorControlRow>().Single().Pick(210, 80);
        sheet.PowerLabel = "Mains";

        sheet.Updates.RaiseDeviceChanged(First);

        sheet.Sut.ControlRows.OfType<NumberControlRow>().Single().Draft.Should().Be("12");
        var colour = sheet.Sut.ControlRows.OfType<ColorControlRow>().Single();
        colour.Hue.Should().Be(210);
        colour.Saturation.Should().Be(80);
    }

    [Fact]
    public async Task A_sheet_reloaded_after_a_gap_keeps_what_was_typed()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Sut.ControlRows.OfType<TextControlRow>().Single().Value = "candle fli";

        sheet.Updates.RaiseResynchronised();

        sheet.Reads.Should().Be(2);
        sheet.Sut.ControlRows.OfType<TextControlRow>().Single().Value.Should().Be("candle fli");
    }

    [Fact]
    public async Task An_open_sheet_does_not_read_for_another_device()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();

        sheet.Updates.RaiseDeviceChanged(Second);

        sheet.Reads.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removed_device_closes_its_sheet_and_says_so(bool afterAGap)
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Removed = true;

        if (afterAGap)
        {
            sheet.Updates.RaiseResynchronised();
        }
        else
        {
            sheet.Updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Device));
        }

        sheet.Notices.Posted.Should().Equal(DeviceDetailViewModel.RemovedNotice);
        sheet.Navigator.Routes.Should().Equal("back");
    }

    [Fact]
    public async Task A_changed_room_and_scene_refresh_their_lists_on_the_home_screen()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var roomName = "Kitchen";
        var sceneName = "Evening";
        var sceneReads = 0;
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [TestData.CreateTypedDeviceSummary(First, Kitchen, roomName, null, null)]);
        api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([TestData.CreateRoom(Kitchen, roomName, 1)]);
        api.ScenesHandler = _ =>
        {
            sceneReads++;
            return Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([Scene(sceneName)]);
        };
        var session = new FakeSessionService
        {
            CurrentUser = TestData.DefaultUser with { Permissions = [MobilePermissions.ScenesControl] },
        };
        using var dashboard = new HomeDashboardViewModel(
            api, TestLists.For(api, updates), new FakeOfflineCacheStore(), updates, new FakeFavouritesService(), new FakeNavigator(),
            new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
            new ViewModeService(api), sessionService: session);
        using var devices = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await dashboard.InitializeAsync();
        await devices.InitializeAsync();
        roomName = "Galley";
        sceneName = "Night";

        updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Room).Add(ChangeKind.Scene));

        dashboard.Rooms.Should().ContainSingle().Which.Name.Should().Be("Galley");
        dashboard.Scenes.Should().ContainSingle().Which.Name.Should().Be("Night");
        sceneReads.Should().Be(2);
        devices.RoomOptions.Select(option => option.Label).Should().Contain("Galley (1)");
    }

    [Fact]
    public async Task A_failed_read_of_a_changed_device_is_made_once_more()
    {
        var rig = await ListRig.LoadedAsync(First);
        rig.Names[First] = "Reading lamp";
        rig.FailingReads = 2;

        rig.Updates.RaiseDeviceChanged(First);
        rig.Clock.Advance(ChangedRead.RepeatAfter);
        rig.Clock.Advance(ChangedRead.RepeatAfter);

        rig.DeviceReads.Should().Equal(First, First);
    }

    [Fact]
    public async Task An_open_sheet_reads_once_more_after_a_failed_read()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Name = "Reading lamp";
        sheet.Fault = new HttpRequestException("unreachable");

        sheet.Updates.RaiseDeviceChanged(First);
        sheet.Clock.Advance(ChangedRead.RepeatAfter);

        sheet.Reads.Should().Be(3);
        sheet.Sut.Device!.FriendlyName.Should().Be("Reading lamp");
    }

    [Fact]
    public async Task A_not_found_answer_that_is_not_the_apis_own_keeps_the_sheet()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Fault = new ApiException(404, "no such page");

        sheet.Updates.RaiseDeviceChanged(First);

        sheet.Notices.Posted.Should().BeEmpty();
        sheet.Navigator.Routes.Should().BeEmpty();
    }

    [Fact]
    public async Task An_older_answer_cannot_replace_a_reloaded_sheet()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        var older = sheet.Detail(First);
        var held = sheet.Held = new TaskCompletionSource<TypedDeviceDetailResponse>();
        sheet.Updates.RaiseDeviceChanged(First);
        sheet.Name = "Reading lamp";
        sheet.Updates.RaiseResynchronised();

        held.SetResult(older);

        sheet.Sut.Device!.FriendlyName.Should().Be("Reading lamp");
    }

    [Fact]
    public async Task A_number_being_dragged_survives_a_rebuilt_sheet()
    {
        var sheet = new SheetRig();
        await sheet.LoadAsync();
        sheet.Sut.ControlRows.OfType<NumberControlRow>().Single().Value = 42;
        sheet.PowerLabel = "Mains";

        sheet.Updates.RaiseDeviceChanged(First);

        sheet.Sut.ControlRows.OfType<NumberControlRow>().Single().Value.Should().Be(42);
    }

    [Fact]
    public async Task A_renamed_device_is_placed_again_on_the_devices_screen()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var firstName = "Attic";
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Named(First, firstName), Named(Second, "Cellar")]);
        api.DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id) with { FriendlyName = firstName });
        using var devices = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await devices.InitializeAsync();
        firstName = "Yard";

        updates.RaiseDeviceChanged(First);

        devices.VisibleDevices.Select(device => device.FriendlyName).Should().Equal("Cellar", "Yard");
    }

    [Fact]
    public async Task An_older_room_answer_is_dropped()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [TestData.CreateTypedDeviceSummary(First, Kitchen, "Kitchen", null, null)]);
        api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([TestData.CreateRoom(Kitchen, "Kitchen", 1)]);
        using var devices = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await devices.InitializeAsync();
        var slow = new TaskCompletionSource<IReadOnlyCollection<RoomResponse>>();
        api.RoomsHandler = _ => slow.Task;
        updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Room));
        api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([TestData.CreateRoom(Kitchen, "Galley", 1)]);
        updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Room));

        slow.SetResult([TestData.CreateRoom(Kitchen, "Pantry", 1)]);

        devices.Rooms.Should().ContainSingle().Which.Name.Should().Be("Galley");
    }

    [Fact]
    public async Task A_change_that_arrives_while_the_connection_ends_is_dropped()
    {
        var rig = await HubRig.StartAsync();
        rig.Connection.Disposing = () => rig.Connection.RaiseJson("changed", """{"kind":"Room"}""");

        await rig.Client.StopAsync();
        rig.Clock.Advance(DeviceUpdatesClient.ChangeCollectWindow);

        rig.Changes.Should().BeEmpty();
    }

    [Fact]
    public void Favourites_changed_elsewhere_are_announced()
    {
        var updates = new FakeDeviceUpdatesClient();
        var favourites = new FavouritesService(new FakeReeveApiClient(), updatesClient: updates);
        var announced = 0;
        favourites.Changed += (_, _) => announced++;

        updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Device));
        updates.RaiseChanged(new ServerChanges().Add(ChangeKind.Preferences, [TestData.DefaultUser.Id]));

        announced.Should().Be(1);
    }

    private static SceneSummaryResponse Scene(string name) =>
        new(Guid.Parse("cccccccc-0000-0000-0000-000000000001"), name, null, null, null, true, 0, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static TypedDeviceSummaryResponse Named(Guid id, string name) =>
        TestData.CreateTypedDeviceSummary(id, Kitchen, "Kitchen", null, null) with { FriendlyName = name };

    private sealed class HubRig
    {
        public required DeviceUpdatesClient Client { get; init; }

        public required FakeDeviceHubConnection Connection { get; init; }

        public required FakeTimeProvider Clock { get; init; }

        public List<ServerChanges> Changes { get; } = [];

        public static async Task<HubRig> StartAsync()
        {
            var factory = new FakeDeviceHubConnectionFactory();
            var connection = factory.Enqueue(new FakeDeviceHubConnection());
            var clock = new FakeTimeProvider();
            var client = new DeviceUpdatesClient(
                new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory,
                new FakeMainThreadDispatcher(), new FakeNetworkAvailability(), clock, new RecordingLogger<DeviceUpdatesClient>())
            {
                ListRefreshSpreadFraction = () => 1.0,
            };
            var rig = new HubRig { Client = client, Connection = connection, Clock = clock };
            client.DataChanged += rig.Changes.Add;
            await client.StartAsync();
            return rig;
        }
    }

    private sealed class ListRig
    {
        public ListRig(IEnumerable<Guid> ids)
        {
            Ids = [.. ids];
            var api = new FakeReeveApiClient
            {
                DevicesHandler = async _ =>
                {
                    ListReads++;
                    await Gate;
                    return [.. Ids.Select(Summary)];
                },
                DeviceHandler = (id, _) =>
                {
                    DeviceReads.Add(id);
                    if (FailingReads > 0)
                    {
                        FailingReads--;
                        return Task.FromException<TypedDeviceDetailResponse>(new HttpRequestException("unreachable"));
                    }

                    return Ids.Contains(id)
                        ? Task.FromResult(TestData.CreateDeviceDetail(id) with { FriendlyName = NameOf(id) })
                        : Task.FromException<TypedDeviceDetailResponse>(new ApiException(404, "gone", "device.not-found"));
                },
            };
            List = new DeviceList(api, new FakeSessionService(), Updates, new FakeMainThreadDispatcher(), Clock);
        }

        public FakeTimeProvider Clock { get; } = new();

        public int FailingReads { get; set; }

        public List<Guid> Ids { get; }

        public Dictionary<Guid, string> Names { get; } = [];

        public FakeDeviceUpdatesClient Updates { get; } = new();

        public DeviceList List { get; }

        public Task Gate { get; set; } = Task.CompletedTask;

        public int ListReads { get; private set; }

        public List<Guid> DeviceReads { get; } = [];

        public static async Task<ListRig> LoadedAsync(params Guid[] ids)
        {
            var rig = new ListRig(ids);
            await rig.List.GetAsync();
            return rig;
        }

        private string NameOf(Guid id) => Names.GetValueOrDefault(id, "Lamp");

        private TypedDeviceSummaryResponse Summary(Guid id) =>
            TestData.CreateTypedDeviceSummary(id, null, null, null, null) with { FriendlyName = NameOf(id) };
    }

    private sealed class SheetRig
    {
        public SheetRig()
        {
            var api = new FakeReeveApiClient
            {
                DeviceHandler = (id, _) =>
                {
                    Reads++;
                    if (Fault is { } fault)
                    {
                        Fault = null;
                        return Task.FromException<TypedDeviceDetailResponse>(fault);
                    }

                    if (Held is { } held)
                    {
                        Held = null;
                        return held.Task;
                    }

                    return Removed
                        ? Task.FromException<TypedDeviceDetailResponse>(new ApiException(404, "gone", "device.not-found"))
                        : Task.FromResult(Detail(id));
                },
                HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            };
            Sut = new DeviceDetailViewModel(
                api, new FakeOfflineCacheStore(), Navigator, Updates, new ViewModeService(new FakeReeveApiClient()), notices: Notices, timeProvider: Clock);
        }

        public FakeDeviceUpdatesClient Updates { get; } = new();

        public FakeNavigator Navigator { get; } = new();

        public PostedNotices Notices { get; } = new();

        public DeviceDetailViewModel Sut { get; }

        public string Name { get; set; } = "Lamp";

        public string PowerLabel { get; set; } = "Power";

        public bool Removed { get; set; }

        public Exception? Fault { get; set; }

        public TaskCompletionSource<TypedDeviceDetailResponse>? Held { get; set; }

        public FakeTimeProvider Clock { get; } = new();

        public int Reads { get; private set; }

        public Task LoadAsync() => Sut.LoadAsync(First);

        public TypedDeviceDetailResponse Detail(Guid id) => TestData.CreateDeviceDetail(id, canControl: true) with
        {
            FriendlyName = Name,
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [
                new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, PowerLabel),
                new CapabilityAvailability("light.effect", CapabilityKind.Text, Controllable: true, "Effect"),
                new CapabilityAvailability("light.transition", CapabilityKind.Number, Controllable: true, "Transition"),
                new CapabilityAvailability("light.color", CapabilityKind.Color, Controllable: true, "Colour"),
            ]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["light.effect"] = new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "none"),
            },
        };
    }

    private sealed class PostedNotices : IAppNotices
    {
        public List<string> Posted { get; } = [];

        public void Post(string message) => Posted.Add(message);
    }
}
