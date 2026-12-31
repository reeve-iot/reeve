using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class HomeDashboardViewModelTests
{
    private static readonly DateTimeOffset Instant = new(2026, 7, 22, 18, 24, 0, TimeSpan.Zero);
    private static readonly Guid LivingRoomId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid KidsRoomId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static CapabilityAvailabilityDescriptor LightDescriptor() =>
        new(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power")]);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> LightState(bool on) =>
        new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = Toggle(on),
        };

    private static TypedDeviceSummaryResponse Light(
        Guid id, bool on, Guid? roomId, string? roomName, string name = "Lamp") =>
        new(
            Id: id,
            SourceId: "src-" + id.ToString("N")[..6],
            FriendlyName: name,
            DeviceType: "light",
            Availability: "online",
            RoomId: roomId,
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: Instant,
            LastSeenAtUtc: Instant,
            Freshness: "fresh",
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: LightDescriptor(),
            CanonicalState: LightState(on));

    private static CanonicalCapabilityStateValue Number(double n) => new(CapabilityKind.Number, Number: n);

    private static TypedDeviceSummaryResponse TempSensor(
        Guid id, double value, double? min, double? max, Guid? roomId, string? roomName, string name) =>
        new(
            Id: id,
            SourceId: "src-" + id.ToString("N")[..6],
            FriendlyName: name,
            DeviceType: "sensor",
            Availability: "online",
            RoomId: roomId,
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: Instant,
            LastSeenAtUtc: Instant,
            Freshness: "fresh",
            IsControllable: false,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Sensor,
                [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, Controllable: false, "Temperature", Unit: "celsius", Min: min, Max: max)]),
            CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["sensor.temperature"] = Number(value),
            });

    private static RoomResponse Room(Guid id, string name, int sortOrder) => new(id, name, sortOrder, null, 0, 0);

    private static string LocalHhmm(DateTimeOffset t) =>
        t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    private static ScenePill Pill(Reeve.Mobile.Core.Scenes.SceneChip chip) => new(chip, chip.Name);

    private sealed class Harness
    {
        public FakeReeveApiClient Api { get; } = new();
        public FakeOfflineCacheStore Cache { get; } = new();
        public FakeDeviceUpdatesClient Updates { get; } = new();
        public FakeFavouritesService Favourites { get; } = new();
        public FakeNavigator Navigator { get; } = new();
        public FakeApiConfigurationStore ApiConfig { get; } = new();
        public FakeMainThreadDispatcher Dispatcher { get; } = new();

        public HomeDashboardViewModel Build(ISessionService? session = null, Func<DateTimeOffset>? clock = null, TimeProvider? time = null, DeviceList? list = null) => new(
            Api, list ?? TestLists.For(Api, Updates), Cache, Updates, Favourites, Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(Api), ApiConfig, clock ?? (() => Instant),
            timeProvider: time, sessionService: session, favouritesChanged: Favourites, mainThread: Dispatcher);
    }

    private static TypedDeviceSummaryResponse Outlet(Guid id, double watts) =>
        Light(id, on: true, LivingRoomId, "Living room", "Plug") with
        {
            DeviceType = "outlet",
            AvailabilityDescriptor = new(DeviceType.Outlet, [new CapabilityAvailability("outlet.power.power", CapabilityKind.Number, Controllable: false, "Power", Unit: "watt")]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?> { ["outlet.power.power"] = Number(watts) },
        };

    [Fact]
    public async Task Refresh_reports_what_the_server_lists_as_the_power_now()
    {
        var h = new Harness();
        var mainsId = Guid.NewGuid();
        var plugId = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Outlet(mainsId, 1446), Outlet(plugId, 96)]);
        h.Api.MainMeterDevicesHandler = _ => Task.FromResult(new MainMeterDevicesResponse([new MainMeterDevice(mainsId, "outlet.power.energy", [plugId])])
        {
            Draw = new HomeElectricityCount(HomeElectricityBasis.MainMeters, [new CountedReading(mainsId, "Plug", "outlet.power.power")], [], []),
        });

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.Summary.Single(stat => stat.Kind == HomeStatKind.Power).Value.Should().Be(CanonicalValueFormatter.Number(1446, "watt"));
    }

    private sealed class SolarHome
    {
        private readonly Guid mainsId = Guid.NewGuid();
        private readonly Guid plugId = Guid.NewGuid();
        private double mainsWatts = 1500;
        private bool mainsReachable = true;
        private DeviceList list = null!;

        private SolarHome()
        {
            Harness.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                [Outlet(mainsId, mainsWatts), Outlet(plugId, 96)]);
            Harness.Api.MainMeterDevicesHandler = _ =>
            {
                Asked++;
                Activity.Pulse();
                var counted = mainsReachable && mainsWatts >= 0 ? mainsId : plugId;
                return Task.FromResult(new MainMeterDevicesResponse([new MainMeterDevice(mainsId, "outlet.power.energy", [plugId])])
                {
                    Draw = new HomeElectricityCount(HomeElectricityBasis.MainMeters, [new CountedReading(counted, "Plug", "outlet.power.power")], [], []),
                });
            };
        }

        public Harness Harness { get; } = new();

        public FakeTimeProvider Time { get; } = new(Instant);

        public int Asked { get; private set; }

        private ActivitySignal Activity { get; } = new();

        public HomeDashboardViewModel Model { get; private set; } = null!;

        public string? PowerNow => Model.Summary.FirstOrDefault(stat => stat.Kind == HomeStatKind.Power)?.Value;

        public Task ShowsAsync(double watts) => Activity.UntilAsync(() => PowerNow == Watts(watts));

        public Task AskedAsync(int times) => Activity.UntilAsync(() => Asked == times);

        public static async Task<SolarHome> OpenAsync()
        {
            var home = new SolarHome();
            home.list = TestLists.For(home.Harness.Api, home.Harness.Updates);
            home.Model = home.Harness.Build(time: home.Time, list: home.list);
            await home.Model.InitializeAsync();
            home.Model.Summary.CollectionChanged += (_, _) => home.Activity.Pulse();
            return home;
        }

        public void MainsReports(double watts)
        {
            mainsWatts = watts;
            Harness.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
                mainsId, null, Instant, Instant, "fresh", "outlet",
                new Dictionary<string, CanonicalCapabilityStateValue?> { ["outlet.power.power"] = Number(watts) }));
        }

        public Task AnotherScreenReadsAsync(double watts)
        {
            mainsWatts = watts;
            return list.RefreshAsync();
        }

        public void MainsAvailability(bool reachable)
        {
            mainsReachable = reachable;
            Harness.Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(mainsId, reachable ? "online" : "offline", Instant));
        }
    }

    private static string Watts(double watts) => CanonicalValueFormatter.Number(watts, "watt");

    [Fact]
    public async Task A_main_meter_turning_to_export_and_back_asks_the_server_again_once_stored_and_a_few_seconds_apart()
    {
        var home = await SolarHome.OpenAsync();

        home.MainsReports(-300);
        home.Time.Advance(TimeSpan.FromMilliseconds(999));
        home.Asked.Should().Be(1);
        home.Time.Advance(TimeSpan.FromMilliseconds(1));
        await home.ShowsAsync(96);
        home.Asked.Should().Be(2);

        home.MainsReports(1500);
        home.MainsReports(-20);
        home.MainsReports(1400);
        home.Time.Advance(TimeSpan.FromMilliseconds(4999));
        home.Asked.Should().Be(2);
        home.Time.Advance(TimeSpan.FromMilliseconds(1));
        await home.ShowsAsync(1400);
        home.Asked.Should().Be(3);

        home.MainsReports(1300);
        home.Time.Advance(TimeSpan.FromSeconds(10));
        home.Asked.Should().Be(3);

        home.MainsReports(-300);
        home.Time.Advance(TimeSpan.FromMilliseconds(900));
        home.MainsReports(1500);
        home.Time.Advance(TimeSpan.FromMilliseconds(100));
        await home.AskedAsync(4);
        home.Time.Advance(TimeSpan.FromSeconds(5));
        await home.AskedAsync(5);
    }

    [Fact]
    public async Task A_main_meter_going_offline_asks_the_server_again()
    {
        var home = await SolarHome.OpenAsync();

        home.MainsAvailability(reachable: false);
        home.Time.Advance(TimeSpan.FromSeconds(1));
        await home.ShowsAsync(96);

        home.Asked.Should().Be(2);
    }

    [Fact]
    public async Task A_main_meter_found_exporting_when_another_screen_reads_the_list_asks_the_server_again()
    {
        var home = await SolarHome.OpenAsync();

        await home.AnotherScreenReadsAsync(-300);
        home.Time.Advance(TimeSpan.FromSeconds(1));
        await home.ShowsAsync(96);

        home.Asked.Should().Be(2);
    }

    [Fact]
    public async Task Refresh_projectsSummaryAndRooms_fromHouseholdCounts()
    {
        var h = new Harness();
        var rooms = new[] { Room(LivingRoomId, "Living room", 1), Room(KidsRoomId, "Kids", 0) };
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room"),
            Light(Guid.NewGuid(), on: false, LivingRoomId, "Living room"),
            Light(Guid.NewGuid(), on: true, KidsRoomId, "Kids"),
        };
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(rooms);
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);

        var vm = h.Build();
        await vm.InitializeAsync();

        var expected = HouseholdCounts.From(devices, rooms);
        vm.Summary.Should().Equal(expected.Summary);
        vm.Rooms.Select(r => r.Name).Should().ContainInOrder("Kids", "Living room");
        vm.Rooms.Select(r => (r.RoomId, r.OnLabel)).Should().Equal(
            (KidsRoomId, "1 light on"), (LivingRoomId, "1 light on"));
        vm.HasRooms.Should().BeTrue();
        vm.IsOffline.Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_rooms403_rendersDevicesGroupedByRoomName_notOffline()
    {
        var h = new Harness();
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room"),
            Light(Guid.NewGuid(), on: false, KidsRoomId, "Kids"),
        };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => throw new ApiException(403, "rooms.view denied");

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.IsOffline.Should().BeFalse();
        vm.Rooms.Select(r => r.Name).Should().BeEquivalentTo(new[] { "Kids", "Living room" });
        vm.HasRooms.Should().BeTrue();
    }

    [Fact]
    public async Task Refresh_roomsGenericFailure_takes_rooms_from_the_cache_and_keeps_the_devices_read_offline()
    {
        var h = new Harness();
        var cachedRooms = new[] { Room(LivingRoomId, "Living room", 0), Room(KidsRoomId, "Kids", 1) };
        var cachedDevices = new[] { Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room") };
        h.Cache.Dashboard = new DashboardSnapshot(cachedRooms, cachedDevices, Instant);

        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            new[] { Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room"), Light(Guid.NewGuid(), on: true, KidsRoomId, "Kids") });
        h.Api.RoomsHandler = _ => throw new InvalidOperationException("boom");

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.IsOffline.Should().BeTrue();
        vm.Rooms.Select(r => r.Name).Should().ContainInOrder("Living room", "Kids");
        vm.Summary.Single(stat => stat.Kind == HomeStatKind.Lights).Value.Should().Be("2 on");
    }

    [Fact]
    public async Task Refresh_devicesFailure_fallsBackToCache_offline()
    {
        var h = new Harness();
        var cachedDevices = new[] { Light(Guid.NewGuid(), on: false, LivingRoomId, "Living room") };
        h.Cache.Dashboard = new DashboardSnapshot(new[] { Room(LivingRoomId, "Living room", 0) }, cachedDevices, Instant);
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("network down");

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.IsOffline.Should().BeTrue();
        vm.Rooms.Should().ContainSingle();
    }

    [Fact]
    public async Task Refresh_zeroRooms_showsUnsortedGridAndWebAppUrl_summaryStillPopulated()
    {
        var h = new Harness();
        var favId = Guid.NewGuid();
        var devices = new[]
        {
            Light(favId, on: true, roomId: null, roomName: null, "Unplaced A"),
            Light(Guid.NewGuid(), on: false, roomId: null, roomName: null, "Unplaced B"),
        };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([]);
        h.Favourites.Current = [favId];
        h.ApiConfig.Value = "https://home.example.com";

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.HasRooms.Should().BeFalse();
        vm.UnsortedDevices.Should().HaveCount(2);
        vm.UnsortedHead.Should().Be("Everything, unsorted · 2");
        vm.WebAppUrl.Should().Be("https://home.example.com");
        vm.HasSummary.Should().BeTrue();
        vm.Favourites.Should().ContainSingle(t => t.DeviceId == favId);
    }

    [Fact]
    public async Task Refresh_favourites_projectAtMostFour_inServiceOrder()
    {
        var h = new Harness();
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var devices = ids.Select(id => Light(id, on: true, LivingRoomId, "Living room")).ToArray();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = ids.ToList();

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.Favourites.Should().HaveCount(4);
        vm.Favourites.Select(t => t.DeviceId).Should().Equal(ids.Take(4));
    }

    [Fact]
    public async Task A_favourite_added_on_another_client_reaches_the_strip_on_tab_re_entry()
    {
        var h = new Harness();
        var onPhone = Guid.NewGuid();
        var onWeb = Guid.NewGuid();
        var devices = new[]
        {
            Light(onPhone, on: true, LivingRoomId, "Living room"),
            Light(onWeb, on: true, LivingRoomId, "Living room"),
        };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [onPhone];

        var vm = h.Build();
        await vm.InitializeAsync();
        vm.Favourites.Select(t => t.DeviceId).Should().Equal(new[] { onPhone });

        h.Favourites.Current = [onPhone, onWeb];

        await vm.InitializeAsync();
        vm.Favourites.Select(t => t.DeviceId).Should().Equal(
            new[] { onPhone },
            "InitializeAsync is a once-per-lifetime first-load and must stay that way");

        await vm.OnReappearingAsync();

        vm.Favourites.Select(t => t.DeviceId).Should().Equal(
            new[] { onPhone, onWeb },
            "re-entering the Home tab must re-read the favourites the server holds, not trust the first-load snapshot");
    }

    [Fact]
    public async Task Starring_a_device_on_its_sheet_refreshes_the_strip()
    {
        var h = new Harness();
        var first = Guid.NewGuid();
        var starred = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(first, on: true, LivingRoomId, "Living room"), Light(starred, on: true, LivingRoomId, "Living room")]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [first];
        var vm = h.Build();
        await vm.InitializeAsync();

        await h.Favourites.AddAsync(starred);
        h.Favourites.RaiseChanged();

        vm.Favourites.Select(t => t.DeviceId).Should().Equal(first, starred);
    }

    [Fact]
    public async Task A_star_change_is_rendered_on_the_main_thread()
    {
        var h = new Harness();
        var first = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(first, on: true, LivingRoomId, "Living room")]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [first];
        var vm = h.Build();
        await vm.InitializeAsync();
        h.Dispatcher.Defer = true;

        await h.Favourites.RemoveAsync(first);
        h.Favourites.RaiseChanged();

        vm.Favourites.Should().ContainSingle();
        h.Dispatcher.DrainPending();
        vm.Favourites.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disposed_home_no_longer_follows_star_changes()
    {
        var h = new Harness();
        var first = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(first, on: true, LivingRoomId, "Living room")]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [first];
        var vm = h.Build();
        await vm.InitializeAsync();
        vm.Dispose();

        await h.Favourites.RemoveAsync(first);
        h.Favourites.RaiseChanged();

        h.Dispatcher.PostCount.Should().Be(0);
        vm.Favourites.Should().ContainSingle();
    }

    [Fact]
    public async Task Selecting_the_Home_tab_again_re_reads_the_favourites()
    {
        var h = new Harness();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(first, on: true, LivingRoomId, "Living room"), Light(second, on: true, LivingRoomId, "Living room")]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [first];
        var vm = h.Build();
        await vm.InitializeAsync();

        h.Favourites.Current = [first, second];
        ((Reeve.Mobile.Core.Navigation.IHostTabActivation)vm).OnHostTabActivated();

        vm.Favourites.Select(t => t.DeviceId).Should().Equal(first, second);
    }

    [Fact]
    public async Task Tab_re_entry_before_the_first_load_does_not_render_a_half_built_strip()
    {
        var h = new Harness();
        var fav = Guid.NewGuid();
        h.Favourites.Current = [fav];

        var vm = h.Build();

        await vm.OnReappearingAsync();

        vm.Favourites.Should().BeEmpty("nothing is loaded yet — the first load owns the initial render");
    }

    [Fact]
    public async Task DeviceStateChanged_patchesTileInPlace_withoutRebuildingCollection()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        var devices = new[] { Light(id, on: false, LivingRoomId, "Living room") };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [id];

        var vm = h.Build();
        await vm.InitializeAsync();

        var favouritesBefore = vm.Favourites;
        var unsortedBefore = vm.UnsortedDevices;
        vm.Favourites.Single().Tile.Visual.Should().Be(DeviceTileVisualState.Off);

        var resets = 0;
        vm.Favourites.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                resets++;
            }
        };

        h.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            id, null, Instant, Instant, "fresh", "light", LightState(on: true)));

        ReferenceEquals(vm.Favourites, favouritesBefore).Should().BeTrue();
        ReferenceEquals(vm.UnsortedDevices, unsortedBefore).Should().BeTrue();
        resets.Should().Be(0);
        vm.Favourites.Single().DeviceId.Should().Be(id);
        vm.Favourites.Single().Tile.Visual.Should().Be(DeviceTileVisualState.OnBinary);
    }

    [Fact]
    public async Task Commands_routeThroughNavigator()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        var devices = new[] { Light(id, on: true, LivingRoomId, "Living room") };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });

        var vm = h.Build();
        await vm.InitializeAsync();

        await vm.RoomBandTappedCommand.ExecuteAsync(LivingRoomId);
        h.Navigator.LastRoute.Should().Be("devices");
        h.Navigator.LastRoomId.Should().Be(LivingRoomId);

        await vm.TileTappedCommand.ExecuteAsync(id);
        h.Navigator.LastRoute.Should().Be("device");
        h.Navigator.LastDeviceId.Should().Be(id);
    }

    [Fact]
    public async Task Cached_copy_is_said_once_by_the_banner_and_never_calls_a_tile_offline()
    {
        var h = new Harness();
        var favId = Guid.NewGuid();
        var cachedDevices = new[] { Light(favId, on: true, LivingRoomId, "Living room") };
        h.Cache.Dashboard = new DashboardSnapshot(new[] { Room(LivingRoomId, "Living room", 0) }, cachedDevices, Instant);
        h.Favourites.Current = [favId];
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("offline");

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.IsOffline.Should().BeTrue();
        vm.AsOfTime.Should().Be(LocalHhmm(Instant));
        vm.Favourites.Should().NotBeEmpty().And.OnlyContain(t => !t.Tile.IsOffline && t.Tile.Visual != DeviceTileVisualState.OfflineStale);
    }

    private static DateTimeOffset ForeignOffsetCapture()
    {
        var localOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero));
        var foreignOffset = localOffset >= TimeSpan.FromHours(13)
            ? localOffset - TimeSpan.FromHours(1)
            : localOffset + TimeSpan.FromHours(1);
        return new DateTimeOffset(2026, 7, 22, 12, 0, 0, foreignOffset);
    }

    [Fact]
    public async Task Refresh_online_rendersCaptureTimesInLocalTime_notUtc()
    {
        var captured = ForeignOffsetCapture();
        var expectedLocal = LocalHhmm(captured);
        var ownOffset = captured.ToString("HH:mm", CultureInfo.InvariantCulture);
        expectedLocal.Should().NotBe(ownOffset);

        var h = new Harness();
        var id = Guid.NewGuid();
        var devices = new[] { Light(id, on: true, LivingRoomId, "Living room") };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [id];

        var vm = new HomeDashboardViewModel(h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig, () => captured);
        await vm.InitializeAsync();

        vm.AsOfTime.Should().Be(expectedLocal);
        vm.AsOfTime.Should().NotBe(ownOffset);
    }

    [Fact]
    public async Task Refresh_offline_rendersBannerTimeInLocalTime_notUtc()
    {
        var captured = ForeignOffsetCapture();
        var expectedLocal = LocalHhmm(captured);
        var ownOffset = captured.ToString("HH:mm", CultureInfo.InvariantCulture);
        expectedLocal.Should().NotBe(ownOffset);

        var h = new Harness();
        var favId = Guid.NewGuid();
        var cachedDevices = new[] { Light(favId, on: true, LivingRoomId, "Living room") };
        h.Cache.Dashboard = new DashboardSnapshot(new[] { Room(LivingRoomId, "Living room", 0) }, cachedDevices, captured);
        h.Favourites.Current = [favId];
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("offline");

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.IsOffline.Should().BeTrue();
        vm.AsOfTime.Should().Be(expectedLocal);
        vm.AsOfTime.Should().NotBe(ownOffset);
    }

    [Fact]
    public async Task DeviceStateChanged_updatesAggregates_matchingFullProjection()
    {
        var h = new Harness();
        var onLight = Guid.NewGuid();
        var offLight = Guid.NewGuid();
        var temp = Guid.NewGuid();
        var initial = new[]
        {
            Light(onLight, on: true, LivingRoomId, "Living room", "On lamp"),
            Light(offLight, on: false, LivingRoomId, "Living room", "Off lamp"),
            TempSensor(temp, 22.5, min: 18, max: 24, LivingRoomId, "Living room", "Thermo"),
        };
        var rooms = new[] { Room(LivingRoomId, "Living room", 0) };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(initial);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(rooms);

        var vm = h.Build();
        await vm.InitializeAsync();

        h.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            offLight, null, Instant, Instant, "fresh", "light", LightState(on: true)));

        var patched = new[]
        {
            Light(onLight, on: true, LivingRoomId, "Living room", "On lamp"),
            Light(offLight, on: true, LivingRoomId, "Living room", "Off lamp"),
            TempSensor(temp, 22.5, min: 18, max: 24, LivingRoomId, "Living room", "Thermo"),
        };
        var expected = HouseholdCounts.From(patched, rooms);

        vm.Summary.Should().Equal(expected.Summary);
        vm.Summary.Single(stat => stat.Kind == HomeStatKind.Lights).Value.Should().Be("2 on");
        vm.Rooms.Single().OnLabel.Should().Be("2 lights on");
    }

    [Fact]
    public async Task DeviceStateChanged_patchesSummaryInPlace_withoutReset()
    {
        var h = new Harness();
        var offId = Guid.NewGuid();
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room", "On lamp"),
            Light(offId, on: false, LivingRoomId, "Living room", "Off lamp"),
        };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });

        var vm = h.Build();
        await vm.InitializeAsync();

        var summaryBefore = vm.Summary;
        vm.Summary[0].Value.Should().Be("1 on");

        var resets = 0;
        var replaces = 0;
        vm.Summary.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                resets++;
            }

            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
            {
                replaces++;
            }
        };

        h.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            offId, null, Instant, Instant, "fresh", "light", LightState(on: true)));

        ReferenceEquals(vm.Summary, summaryBefore).Should().BeTrue();
        resets.Should().Be(0);
        replaces.Should().Be(1);
        vm.Summary[0].Value.Should().Be("2 on");
    }

    [Fact]
    public async Task DeviceStateChanged_patchesBackingListInPlace_withoutMutatingTheCacheSnapshotList()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        var snapshotDevices = new List<TypedDeviceSummaryResponse> { Light(id, on: false, LivingRoomId, "Living room") };
        h.Cache.Dashboard = new DashboardSnapshot(
            new List<RoomResponse> { Room(LivingRoomId, "Living room", 0) }, snapshotDevices, Instant);
        h.Favourites.Current = [id];
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("offline");

        var vm = h.Build();
        await vm.InitializeAsync();
        vm.IsOffline.Should().BeTrue();
        snapshotDevices.Single().CanonicalState!["light.isOn"]!.Toggle.Should().Be(false);

        h.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            id, null, Instant, Instant, "fresh", "light", LightState(on: true)));

        vm.Favourites.Single().Tile.IsOn.Should().BeTrue();
        snapshotDevices.Single().CanonicalState!["light.isOn"]!.Toggle.Should().Be(false);
    }

    [Fact]
    public async Task DeviceStateChanged_withRooms_skipsOffscreenUnsortedGrid_butRepopulatesOnTransition()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        var withRooms = new[] { Light(id, on: false, LivingRoomId, "Living room") };
        var rooms = new[] { Room(LivingRoomId, "Living room", 0) };
        var currentDevices = withRooms;
        var currentRooms = (IReadOnlyCollection<RoomResponse>)rooms;
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(currentDevices);
        h.Api.RoomsHandler = _ => Task.FromResult(currentRooms);

        var vm = h.Build();
        await vm.InitializeAsync();
        vm.HasRooms.Should().BeTrue();

        vm.UnsortedDevices.Should().BeEmpty();

        var unsortedReplaces = 0;
        vm.UnsortedDevices.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
            {
                unsortedReplaces++;
            }
        };

        h.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            id, null, Instant, Instant, "fresh", "light", LightState(on: true)));

        unsortedReplaces.Should().Be(0);
        vm.UnsortedDevices.Should().BeEmpty();
        vm.Summary[0].Value.Should().Be("1 on");

        currentRooms = Array.Empty<RoomResponse>();
        currentDevices = new[] { Light(id, on: true, roomId: null, roomName: null) };
        await vm.RefreshAsync(CancellationToken.None);

        vm.HasRooms.Should().BeFalse();
        vm.UnsortedDevices.Single(t => t.DeviceId == id).StatusLine.Should().StartWith("On");
    }

    [Fact]
    public async Task Refresh_rendersCaptureTimes_inInjectedLocalZone_notAmbientZone()
    {
        var captured = new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero);
        var zone = TimeZoneInfo.CreateCustomTimeZone("test+5", TimeSpan.FromHours(5), "test+5", "test+5");
        var tp = new FixedZoneTimeProvider(zone);

        var h = new Harness();
        var id = Guid.NewGuid();
        var devices = new[] { Light(id, on: true, LivingRoomId, "Living room") };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[] { Room(LivingRoomId, "Living room", 0) });
        h.Favourites.Current = [id];

        var vm = new HomeDashboardViewModel(
            h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig, () => captured, tp);
        await vm.InitializeAsync();

        vm.AsOfTime.Should().Be("17:00");
    }

    private sealed class FixedZoneTimeProvider : TimeProvider
    {
        private readonly TimeZoneInfo zone;

        public FixedZoneTimeProvider(TimeZoneInfo zone) => this.zone = zone;

        public override TimeZoneInfo LocalTimeZone => zone;
    }

    [Fact]
    public async Task Initialize_isIdempotent_andStartsUpdatesOnce()
    {
        var h = new Harness();
        var vm = h.Build();

        await vm.InitializeAsync();
        await vm.InitializeAsync();

        h.Updates.StartCalls.Should().Be(1);
    }

    private static SceneSummaryResponse Scene(string name, bool enabled, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), name, null, null, Color: "should-be-ignored", enabled, 0, null, Instant, Instant);

    [Fact]
    public async Task Refresh_projectsScenes_enabledOnly_orderedByName_viaProjection()
    {
        var h = new Harness();
        var scenes = new[]
        {
            Scene("Movie", enabled: true),
            Scene("Away", enabled: false),
            Scene("Bedtime", enabled: true),
        };
        h.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(scenes);

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.Scenes.Select(s => s.Name).Should().Equal("Bedtime", "Movie");
        vm.Scenes.Should().NotBeEmpty().And.OnlyContain(s => s.IsRunning == false);
        vm.HasScenes.Should().BeTrue();
        vm.Scenes.Should().Equal(Reeve.Mobile.Core.Scenes.SceneChipProjection.Project(scenes, runningSceneId: null));
    }

    [Fact]
    public async Task Refresh_forARoleWithoutAScenePermission_doesNotAskForScenes_andHidesTheSection()
    {
        var h = new Harness();
        var requested = false;
        h.Api.ScenesHandler = _ =>
        {
            requested = true;
            return Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(new[] { Scene("Movie", enabled: true) });
        };
        var session = new FakeSessionService { CurrentUser = TestData.DefaultUser with { Permissions = ["devices.view"] } };

        var vm = h.Build(session);
        await vm.InitializeAsync();

        requested.Should().BeFalse();
        vm.HasScenes.Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_noEnabledScenes_hidesSection()
    {
        var h = new Harness();
        h.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
            new[] { Scene("Away", enabled: false) });

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.Scenes.Should().BeEmpty();
        vm.HasScenes.Should().BeFalse();
    }

    [Fact]
    public async Task ActivateScene_activates_andShowsChangeStrip_reflectingDispatchedCount()
    {
        var h = new Harness();
        var sceneId = Guid.NewGuid();
        Guid? activated = null;
        h.Api.ActivateSceneHandler = (id, _) =>
        {
            activated = id;
            return Task.FromResult(new SceneActivationResult(7, Array.Empty<SkippedSceneAction>()));
        };
        var presenter = new FakeChangeStripPresenter();
        var vm = new HomeDashboardViewModel(
            h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig, () => Instant,
            timeProvider: null, changeStrip: presenter);

        await vm.ScenePillTappedCommand.ExecuteAsync(Pill(new Reeve.Mobile.Core.Scenes.SceneChip(sceneId, "Movie", false)));

        activated.Should().Be(sceneId);
        presenter.ShowCalls.Should().Be(1);
        presenter.LastState!.Message.Should().Be("Leaving · 7 things changed");
        presenter.LastState.Visible.Should().BeTrue();
    }

    [Fact]
    public async Task ActivateScene_withNullPresenter_stillActivates_andDoesNotThrow()
    {
        var h = new Harness();
        var sceneId = Guid.NewGuid();
        Guid? activated = null;
        h.Api.ActivateSceneHandler = (id, _) =>
        {
            activated = id;
            return Task.FromResult(new SceneActivationResult(1, Array.Empty<SkippedSceneAction>()));
        };
        var vm = h.Build();

        var act = async () => await vm.ScenePillTappedCommand.ExecuteAsync(Pill(new Reeve.Mobile.Core.Scenes.SceneChip(sceneId, "Movie", false)));

        await act.Should().NotThrowAsync();
        activated.Should().Be(sceneId);
    }

    [Fact]
    public async Task ActivateScene_activationThrows_doesNotThrow_andShowsFailureStrip()
    {
        var h = new Harness();
        h.Api.ActivateSceneHandler = (_, _) => throw new ApiException(403, "scenes.run denied");
        var presenter = new FakeChangeStripPresenter();
        var vm = new HomeDashboardViewModel(
            h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig, () => Instant,
            timeProvider: null, changeStrip: presenter);

        var act = async () => await vm.ScenePillTappedCommand.ExecuteAsync(Pill(new Reeve.Mobile.Core.Scenes.SceneChip(Guid.NewGuid(), "Movie", false)));

        await act.Should().NotThrowAsync();
        presenter.ShowCalls.Should().Be(1);
        presenter.LastState!.Message.Should().Be(Reeve.Mobile.Core.Scenes.ChangeStrip.FailureMessage);
        presenter.LastState.Visible.Should().BeTrue();
    }

    [Fact]
    public async Task ActivateScene_activationThrowsOffline_withNullPresenter_doesNotThrow_andShowsNoStrip()
    {
        var h = new Harness();
        h.Api.ActivateSceneHandler = (_, _) => throw new HttpRequestException("offline");
        var vm = h.Build();

        var act = async () => await vm.ScenePillTappedCommand.ExecuteAsync(Pill(new Reeve.Mobile.Core.Scenes.SceneChip(Guid.NewGuid(), "Movie", false)));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Refresh_scenesFetchThrows_doesNotBreakHomeRefresh()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        var devices = new[] { Light(id, on: true, LivingRoomId, "Living room") };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(
            new[] { Room(LivingRoomId, "Living room", 0) });
        h.Api.ScenesHandler = _ => throw new InvalidOperationException("scenes down");

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.HasRooms.Should().BeTrue();
        vm.Rooms.Should().ContainSingle();
        vm.IsOffline.Should().BeFalse();
        vm.Scenes.Should().BeEmpty();
        vm.HasScenes.Should().BeFalse();
    }

    private static SceneSummaryResponse[] ManyScenes(int count) =>
        [.. Enumerable.Range(1, count).Select(n => Scene($"Scene {n:00}", enabled: true))];

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(5, 5, false)]
    [InlineData(6, 6, false)]
    [InlineData(7, 6, true)]
    [InlineData(9, 6, true)]
    public async Task Scenes_wrapAsPills_andFromTheSeventhAPlusNPillOpensTheRest(int total, int pills, bool hasMore)
    {
        var h = new Harness();
        h.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(ManyScenes(total));

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.HasScenes.Should().Be(total > 0);
        vm.ScenePills.Where(pill => pill.IsScene).Should().HaveCount(pills);
        vm.ScenePills.Where(pill => pill.IsMore).Select(pill => pill.Text)
            .Should().Equal(hasMore ? new[] { $"+{total - pills}" } : []);
        vm.Scenes.Should().HaveCount(total, "the full list is still held for the sheet");
    }

    [Fact]
    public async Task ThePlusNPill_opensTheFullList_andATapThereRunsTheScene()
    {
        var h = new Harness();
        var activated = new List<Guid>();
        h.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(ManyScenes(9));
        h.Api.ActivateSceneHandler = (id, _) =>
        {
            activated.Add(id);
            return Task.FromResult(new SceneActivationResult(2, Array.Empty<SkippedSceneAction>()));
        };
        var vm = h.Build();
        await vm.InitializeAsync();
        SceneListSheetViewModel? sheet = null;
        vm.AllScenesRequested += opened => sheet = opened;

        await vm.ScenePillTappedCommand.ExecuteAsync(vm.ScenePills.Single(pill => pill.IsMore));

        sheet.Should().NotBeNull();
        sheet!.Scenes.Should().HaveCount(9);
        var closed = false;
        sheet.Closed = () => closed = true;
        var hidden = vm.Scenes[8];
        await sheet.RunCommand.ExecuteAsync(hidden);

        closed.Should().BeTrue();
        activated.Should().Equal(hidden.Id);
    }

    [Fact]
    public async Task ATapOnAScenePill_runsThatScene()
    {
        var h = new Harness();
        var activated = new List<Guid>();
        h.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(ManyScenes(3));
        h.Api.ActivateSceneHandler = (id, _) =>
        {
            activated.Add(id);
            return Task.FromResult(new SceneActivationResult(1, Array.Empty<SkippedSceneAction>()));
        };
        var vm = h.Build();
        await vm.InitializeAsync();

        var second = vm.ScenePills[1];
        await vm.ScenePillTappedCommand.ExecuteAsync(second);

        activated.Should().Equal(second.Scene!.Id);
    }

    [Fact]
    public async Task TheHeading_followsTheHourAndSpeaksEnglish()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test+2", TimeSpan.FromHours(2), "test+2", "test+2");
        var h = new Harness();
        var vm = new HomeDashboardViewModel(
            h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System),
            new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig,
            () => new DateTimeOffset(2026, 10, 29, 13, 30, 0, TimeSpan.Zero), new FixedZoneTimeProvider(zone));

        await vm.InitializeAsync();

        vm.Greeting.Should().Be("Good afternoon");
        vm.DateLine.Should().Be("Thu, Oct 29");
    }

    [Fact]
    public async Task AnEmptyHousehold_showsNoSummaryNoFavouritesNoScenesNoRooms()
    {
        var h = new Harness();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([]);
        h.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([]);

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.HasSummary.Should().BeFalse();
        vm.Summary.Should().BeEmpty();
        vm.HasFavourites.Should().BeFalse();
        vm.HasScenes.Should().BeFalse();
        vm.HasRooms.Should().BeFalse();
        vm.HasNoRooms.Should().BeTrue("the no-rooms guidance replaces the Rooms list");
        vm.Greeting.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task ARoom_saysHowManyLightsAreOnOnlyWhenOneIs_andItsTemperatureOnlyWhenItHasOne()
    {
        var h = new Harness();
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(
            [Room(LivingRoomId, "Living room", 0), Room(KidsRoomId, "Kids", 1)]);
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
        [
            Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room"),
            TempSensor(Guid.NewGuid(), 21.5, null, null, LivingRoomId, "Living room", "Thermo"),
            Light(Guid.NewGuid(), on: false, KidsRoomId, "Kids"),
        ]);

        var vm = h.Build();
        await vm.InitializeAsync();

        var living = vm.Rooms.Single(r => r.Name == "Living room");
        living.HasOn.Should().BeTrue();
        living.OnLabel.Should().Be("1 light on");
        living.HasTemperature.Should().BeTrue();
        living.Tone.Should().Be(TileTone.Warn);

        var kids = vm.Rooms.Single(r => r.Name == "Kids");
        kids.HasOn.Should().BeFalse("a room with nothing on says nothing, never \"0 of 1 on\"");
        kids.OnLabel.Should().BeEmpty();
        kids.HasTemperature.Should().BeFalse();
        kids.Tone.Should().Be(TileTone.None);
    }

    [Fact]
    public async Task ARoomWithOnlyAPlugOn_hasNoCountAndTheNeutralTone()
    {
        var h = new Harness();
        var plug = Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room") with
        {
            DeviceType = "switch",
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(
                DeviceType.Switch, [new CapabilityAvailability("switch.isOn", CapabilityKind.Toggle, true, "Power")]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["switch.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
            },
        };
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([Room(LivingRoomId, "Living room", 0)]);
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([plug]);

        var vm = h.Build();
        await vm.InitializeAsync();

        var living = vm.Rooms.Single();
        living.HasOn.Should().BeFalse();
        living.OnLabel.Should().BeEmpty();
        living.Tone.Should().Be(TileTone.None);
    }

    [Fact]
    public async Task AFavouriteToggle_sendsTheFlipOfItsOnOffSwitch_andShowsItAtOnce()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(id, on: true, LivingRoomId, "Living room")]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([Room(LivingRoomId, "Living room", 0)]);
        h.Favourites.Current = [id];
        DeviceCommand? sent = null;
        var rowWhileSending = true;
        var vmRef = new List<HomeDashboardViewModel>();
        h.Api.SendCanonicalCommandHandler = (deviceId, command, _) =>
        {
            sent = command;
            rowWhileSending = vmRef[0].Favourites.Single().ToggleOn;
            return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, "x", "Accepted", null, Instant, Instant));
        };
        var vm = h.Build();
        vmRef.Add(vm);
        await vm.InitializeAsync();

        var row = vm.Favourites.Single();
        row.CanToggle.Should().BeTrue();
        row.ToggleEnabled.Should().BeTrue();
        row.ToggleOn.Should().BeTrue();
        await vm.ToggleDeviceCommand.ExecuteAsync(row.DeviceId);

        sent!.Values.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Toggle("light.isOn", false));
        rowWhileSending.Should().BeFalse("the row answers the tap before the server does");
        vm.Favourites.Single().ToggleOn.Should().BeFalse();
    }

    [Fact]
    public async Task AFailedToggle_isReportedOnTheChangeStrip_andPutsTheRowBack()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(id, on: false, LivingRoomId, "Living room")]);
        h.Favourites.Current = [id];
        h.Api.SendCanonicalCommandHandler = (_, _, _) => throw new InvalidOperationException("offline");
        var presenter = new FakeChangeStripPresenter();
        var vm = new HomeDashboardViewModel(
            h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System),
            new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig, () => Instant,
            timeProvider: null, changeStrip: presenter);
        await vm.InitializeAsync();

        await vm.ToggleDeviceCommand.ExecuteAsync(vm.Favourites.Single().DeviceId);

        presenter.LastState!.Message.Should().Be("Could not switch Lamp.");
        vm.Favourites.Single().ToggleOn.Should().BeFalse("the refused command is taken back");
    }

    [Fact]
    public async Task AnUnreachableFavourite_hasNoToggle()
    {
        var h = new Harness();
        var id = Guid.NewGuid();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [Light(id, on: true, LivingRoomId, "Living room") with { Availability = "offline" }]);
        h.Favourites.Current = [id];

        var vm = h.Build();
        await vm.InitializeAsync();

        vm.Favourites.Single().CanToggle.Should().BeFalse();
    }

    private static (Harness H, FakeChangeStripPresenter Strip, HomeDashboardViewModel Vm) FavouriteHome(
        params TypedDeviceSummaryResponse[] devices)
    {
        var h = new Harness();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([Room(LivingRoomId, "Living room", 0)]);
        h.Favourites.Current = devices.Select(d => d.Id).ToList();
        var strip = new FakeChangeStripPresenter();
        var vm = new HomeDashboardViewModel(
            h.Api, TestLists.For(h.Api, h.Updates), h.Cache, h.Updates, h.Favourites, h.Navigator, new ScriptedBabyMonitorApiClient(TimeProvider.System),
            new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(h.Api), h.ApiConfig, () => Instant,
            timeProvider: null, changeStrip: strip);
        return (h, strip, vm);
    }

    private static DeviceCommandResponse Accepted(Guid id) => new(Guid.NewGuid(), id, "x", "Accepted", null, Instant, Instant);

    [Fact]
    public async Task ARefusedFavouriteToggle_putsTheRowBack_andSaysSoOnTheStrip()
    {
        var id = Guid.NewGuid();
        var (h, strip, vm) = FavouriteHome(Light(id, on: false, LivingRoomId, "Living room"));
        h.Api.SendCanonicalCommandHandler = (_, _, _) => throw new ApiException(503, "The server is busy.");
        await vm.InitializeAsync();

        await vm.ToggleDeviceCommand.ExecuteAsync(id);

        vm.Favourites.Single().ToggleOn.Should().BeFalse();
        strip.LastState!.Message.Should().Be("The server is busy.");
    }

    [Fact]
    public async Task AnAnswerThatNamesAFailure_putsTheRowBack_andSaysSoOnTheStrip()
    {
        var id = Guid.NewGuid();
        var (h, strip, vm) = FavouriteHome(Light(id, on: false, LivingRoomId, "Living room"));
        h.Api.SendCanonicalCommandHandler = (_, _, _) =>
            Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, "x", "Failed", "device busy", Instant, Instant));
        await vm.InitializeAsync();

        await vm.ToggleDeviceCommand.ExecuteAsync(id);

        vm.Favourites.Single().ToggleOn.Should().BeFalse();
        strip.LastState!.Message.Should().Be("Could not switch Lamp.");
    }

    [Fact]
    public async Task ARefusalAfterAnAvailabilityPush_stillPutsTheRowBack()
    {
        var id = Guid.NewGuid();
        var (h, _, vm) = FavouriteHome(Light(id, on: false, LivingRoomId, "Living room"));
        var release = new TaskCompletionSource();
        h.Api.SendCanonicalCommandHandler = async (_, _, _) =>
        {
            await release.Task;
            throw new ApiException(503, "The server is busy.");
        };
        await vm.InitializeAsync();

        var tap = vm.ToggleDeviceCommand.ExecuteAsync(id);
        h.Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(id, "online", Instant.AddSeconds(1)));
        release.SetResult();
        await tap;

        vm.Favourites.Single().ToggleOn.Should().BeFalse("the push kept the echo's state, so the refusal still has to take it back");
    }

    [Fact]
    public async Task AFavouriteWhoseOnOffNeverReported_hasADisabledSwitchThatSendsNothing()
    {
        var id = Guid.NewGuid();
        var unreported = Light(id, on: false, LivingRoomId, "Living room") with { CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>() };
        var sent = 0;
        var (h, _, vm) = FavouriteHome(unreported);
        h.Api.SendCanonicalCommandHandler = (_, _, _) =>
        {
            sent++;
            return Task.FromResult(Accepted(id));
        };
        await vm.InitializeAsync();

        var row = vm.Favourites.Single();
        row.CanToggle.Should().BeTrue();
        row.ToggleEnabled.Should().BeFalse();
        await vm.ToggleDeviceCommand.ExecuteAsync(id);

        sent.Should().Be(0, "a tap must never commit the inverse of a position nobody read");
    }

    [Fact]
    public async Task AViewOnlyUser_hasNoFavouriteSwitch_andNothingIsSent()
    {
        var id = Guid.NewGuid();
        var viewOnly = Light(id, on: true, LivingRoomId, "Living room") with { EffectiveAccess = new EffectiveDeviceAccessResponse(id, false, false, "test", null) };
        var sent = 0;
        var (h, _, vm) = FavouriteHome(viewOnly);
        h.Api.SendCanonicalCommandHandler = (_, _, _) =>
        {
            sent++;
            return Task.FromResult(Accepted(id));
        };
        await vm.InitializeAsync();

        vm.Favourites.Single().CanToggle.Should().BeFalse();
        await vm.ToggleDeviceCommand.ExecuteAsync(id);
        sent.Should().Be(0);
    }

    [Fact]
    public async Task AFavouriteWithQuickActionNone_hasNoSwitch()
    {
        var id = Guid.NewGuid();
        var none = Light(id, on: true, LivingRoomId, "Living room") with
        {
            BasicTilePreferences = new BasicTilePreferencesDto("none", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto),
        };
        var (_, _, vm) = FavouriteHome(none);
        await vm.InitializeAsync();

        vm.Favourites.Single().CanToggle.Should().BeFalse("the household chose no quick action for it");
    }

    [Fact]
    public async Task AFavouriteRow_reads_the_chosen_number_it_has_no_big_field_for()
    {
        var sensor = Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room") with
        {
            DeviceType = "sensor",
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(
                DeviceType.Sensor,
                [new("sensor.humidity", CapabilityKind.Number, false, "Humidity", Unit: "percent_relative_humidity")]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["sensor.humidity"] = new(CapabilityKind.Number, Number: 55),
            },
            BasicTilePreferences = new BasicTilePreferencesDto(
                "auto", BasicTileStateLineDto.FromKeys(["sensor.humidity"]), BasicTileVisibility.Auto),
        };
        var (_, _, vm) = FavouriteHome(sensor);

        await vm.InitializeAsync();

        vm.Favourites.Single().StatusLine.Should().StartWith("Humidity 55");
    }

    [Fact]
    public async Task AFavouriteSwitchInFlight_doesNotBlockTheSwitchOfAnotherRow()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var (h, _, vm) = FavouriteHome(
            Light(first, on: false, LivingRoomId, "Living room", "First"),
            Light(second, on: false, LivingRoomId, "Living room", "Second"));
        var release = new TaskCompletionSource();
        var sentTo = new List<Guid>();
        h.Api.SendCanonicalCommandHandler = async (id, _, _) =>
        {
            sentTo.Add(id);
            if (id == first)
            {
                await release.Task;
            }

            return Accepted(id);
        };
        await vm.InitializeAsync();

        var pending = vm.ToggleDeviceCommand.ExecuteAsync(first);
        await vm.ToggleDeviceCommand.ExecuteAsync(second);
        release.SetResult();
        await pending;

        sentTo.Should().Equal(first, second);
        vm.ToggleDeviceCommand.CanExecute(first).Should().BeTrue();
    }

    [Fact]
    public async Task ATileOfTheUnsortedGrid_switchesThroughTheSameFlow()
    {
        var id = Guid.NewGuid();
        var h = new Harness();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([Light(id, on: false, null, null)]);
        DeviceCommand? sent = null;
        h.Api.SendCanonicalCommandHandler = (deviceId, command, _) =>
        {
            sent = command;
            return Task.FromResult(Accepted(deviceId));
        };
        h.Api.DeviceHandler = (_, _) => Task.FromResult(TestData.CreateDeviceDetail(id) with
        {
            Availability = "online",
            CapturedAtUtc = Instant.AddSeconds(5),
            EffectiveAccess = new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            AvailabilityDescriptor = LightDescriptor(),
            CanonicalState = LightState(on: true),
        });
        var vm = h.Build();
        await vm.InitializeAsync();
        vm.HasRooms.Should().BeFalse();
        vm.UnsortedDevices.Single().ToggleOn.Should().BeFalse();
        vm.UnsortedDevices.Single().CanToggle.Should().BeTrue();

        await vm.ToggleDeviceCommand.ExecuteAsync(id);

        sent!.Values.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Toggle("light.isOn", true));
        vm.UnsortedDevices.Single().ToggleOn.Should().BeTrue();
    }

    [Fact]
    public async Task TappingARunningScene_again_doesNotRunItTwice_andDoesNotBlockAnotherScene()
    {
        var first = new Reeve.Mobile.Core.Scenes.SceneChip(Guid.NewGuid(), "Movie", false);
        var second = new Reeve.Mobile.Core.Scenes.SceneChip(Guid.NewGuid(), "Night", false);
        var h = new Harness();
        var release = new TaskCompletionSource();
        var runs = new List<Guid>();
        h.Api.ActivateSceneHandler = async (id, _) =>
        {
            runs.Add(id);
            if (id == first.Id)
            {
                await release.Task;
            }

            return new SceneActivationResult(1, Array.Empty<SkippedSceneAction>());
        };
        var vm = h.Build();

        var running = vm.ScenePillTappedCommand.ExecuteAsync(Pill(first));
        await vm.ScenePillTappedCommand.ExecuteAsync(Pill(first));
        await vm.ScenePillTappedCommand.ExecuteAsync(Pill(second));
        release.SetResult();
        await running;

        runs.Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task ARoomRow_doesNotCountADeviceBasicHides_whileTheSummaryStillDoes()
    {
        var h = new Harness();
        var hiddenOn = Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room", "Hidden") with
        {
            BasicTilePreferences = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Hidden),
        };
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [hiddenOn, Light(Guid.NewGuid(), on: false, LivingRoomId, "Living room")]);
        h.Api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([Room(LivingRoomId, "Living room", 0)]);
        var vm = h.Build();

        await vm.InitializeAsync();

        vm.ViewMode.Should().Be(ViewMode.Basic);
        vm.Rooms.Single().HasOn.Should().BeFalse("the light that is on is one Basic does not list");
        vm.Summary.Single(stat => stat.Kind == HomeStatKind.Lights).Value.Should().Be("1 on");
    }

    [Fact]
    public async Task While_the_connection_is_out_the_dashboard_says_from_when_its_state_is()
    {
        var h = new Harness();
        var lamp = Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room");
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([lamp]);
        var now = Instant;
        var vm = h.Build(clock: () => now);
        await vm.InitializeAsync();
        vm.ConnectionLine.Should().BeEmpty();
        now = Instant.AddMinutes(7);
        h.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(lamp.Id, null, now, now, "Fresh"));
        now = Instant.AddMinutes(20);

        h.Updates.SetInterrupted(true);
        vm.ConnectionLine.Should().Be($"Not connected. Showing the state from {LocalHhmm(Instant.AddMinutes(7))}.");

        h.Updates.SetInterrupted(false);
        vm.ConnectionLine.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refresh_during_an_outage_moves_the_time_of_the_shown_state()
    {
        var h = new Harness();
        var now = Instant;
        var vm = h.Build(clock: () => now);
        await vm.InitializeAsync();
        h.Updates.SetInterrupted(true);
        now = Instant.AddMinutes(20);

        await vm.RefreshAsync(CancellationToken.None);

        vm.ConnectionLine.Should().Be($"Not connected. Showing the state from {LocalHhmm(now)}.");
    }

    [Fact]
    public async Task A_dashboard_showing_the_saved_copy_leaves_the_outage_to_the_offline_banner()
    {
        var h = new Harness();
        var vm = h.Build();
        await vm.InitializeAsync();
        h.Updates.SetInterrupted(true);
        h.Api.DevicesHandler = _ => throw new HttpRequestException("server down");

        await vm.RefreshAsync(CancellationToken.None);

        vm.IsOffline.Should().BeTrue();
        vm.ConnectionLine.Should().BeEmpty();
    }
}

internal sealed class FakeFavouritesService : IFavouritesService, IFavouritesChangeSignal
{
    public event EventHandler? Changed;

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public List<Guid> Current { get; set; } = [];
    public IReadOnlyList<Guid>? LastSet { get; private set; }

    public Task<IReadOnlyList<Guid>> GetAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Current.ToList());

    public Task<FavouriteWriteResult> AddAsync(Guid deviceId, CancellationToken ct = default)
    {
        if (!Current.Contains(deviceId))
        {
            Current.Add(deviceId);
        }

        return Task.FromResult(new FavouriteWriteResult(Current.ToList(), true));
    }

    public Task<FavouriteWriteResult> RemoveAsync(Guid deviceId, CancellationToken ct = default)
    {
        Current.Remove(deviceId);
        return Task.FromResult(new FavouriteWriteResult(Current.ToList(), true));
    }

    public Task<FavouriteWriteResult> SetAsync(IReadOnlyList<Guid> deviceIds, CancellationToken ct = default)
    {
        LastSet = deviceIds.ToList();
        Current = deviceIds.ToList();
        return Task.FromResult(new FavouriteWriteResult(Current.ToList(), true));
    }

    public void ClearCache()
    {
    }
}

internal sealed class FakeChangeStripPresenter : IChangeStripPresenter
{
    public Reeve.Mobile.Core.Scenes.ChangeStripState? LastState { get; private set; }

    public int ShowCalls { get; private set; }

    public void Show(Reeve.Mobile.Core.Scenes.ChangeStripState state)
    {
        LastState = state;
        ShowCalls++;
    }
}
