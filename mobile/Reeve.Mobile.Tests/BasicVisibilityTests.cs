using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class BasicVisibilityTests
{
    private static readonly Guid RoomId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly DateTimeOffset Now = new(2026, 7, 22, 21, 2, 0, TimeSpan.Zero);

    private static TypedDeviceSummaryResponse Typed(string deviceType, BasicTileVisibility? visibility = null)
    {
        var device = TestData.CreateTypedDeviceSummary(Guid.NewGuid(), RoomId, "Salon", null, null) with
        {
            DeviceType = deviceType,
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(
                DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power")]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) },
        };
        return visibility is BasicTileVisibility v
            ? device with { BasicTilePreferences = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, v) }
            : device;
    }

    private static UserPreferencesResponse Preferences(object? viewMode) =>
        new([], viewMode is null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?> { ["viewMode"] = viewMode });

    [Fact]
    public void An_absent_or_unrecognised_mode_is_basic_as_on_the_web()
    {
        DeviceVisibility.ResolveViewMode(null).Should().Be(ViewMode.Basic);
        DeviceVisibility.ResolveViewMode(new Dictionary<string, object?>()).Should().Be(ViewMode.Basic);
        DeviceVisibility.ResolveViewMode(new Dictionary<string, object?> { ["viewMode"] = "expert" }).Should().Be(ViewMode.Basic);
        DeviceVisibility.ResolveViewMode(new Dictionary<string, object?> { ["viewMode"] = 3 }).Should().Be(ViewMode.Basic);
        DeviceVisibility.ResolveViewMode(new Dictionary<string, object?> { ["viewMode"] = null }).Should().Be(ViewMode.Basic);
    }

    [Fact]
    public void Advanced_is_read_whether_the_bag_holds_a_string_or_parsed_json()
    {
        DeviceVisibility.ResolveViewMode(new Dictionary<string, object?> { ["viewMode"] = "advanced" })
            .Should().Be(ViewMode.Advanced);

        var parsed = JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"viewMode":"advanced"}""")!;
        DeviceVisibility.ResolveViewMode(parsed).Should().Be(ViewMode.Advanced);
    }

    [Fact]
    public async Task The_service_reads_the_mode_from_the_preferences_and_keeps_the_last_one_when_a_read_fails()
    {
        var api = new FakeReeveApiClient { MyPreferencesHandler = _ => Task.FromResult(Preferences("advanced")) };
        var sut = new ViewModeService(api);
        sut.Current.Should().Be(ViewMode.Basic, "until a read succeeds the web's default applies");

        (await sut.RefreshAsync()).Should().Be(ViewMode.Advanced);
        sut.Current.Should().Be(ViewMode.Advanced);

        api.MyPreferencesHandler = _ => throw new InvalidOperationException("offline");
        (await sut.RefreshAsync()).Should().Be(ViewMode.Advanced);

        api.MyPreferencesHandler = _ => Task.FromResult(Preferences("basic"));
        (await sut.RefreshAsync()).Should().Be(ViewMode.Basic);
    }

    [Theory]
    [InlineData("Coordinator", false)]
    [InlineData("coordinator", false)]
    [InlineData("Phone", false)]
    [InlineData("Presence", false)]
    [InlineData("a-type-this-build-has-never-heard-of", false)]
    [InlineData("Light", true)]
    public void Basic_hides_infrastructure_and_personal_devices_and_nothing_else(string deviceType, bool shown) =>
        DeviceVisibility.IsShown(Typed(deviceType), ViewMode.Basic).Should().Be(shown);

    [Theory]
    [InlineData("Coordinator", false)]
    [InlineData("coordinator", false)]
    [InlineData("a-type-this-build-has-never-heard-of", false)]
    [InlineData("Phone", true)]
    [InlineData("Light", true)]
    public void Advanced_hides_infrastructure_only(string deviceType, bool shown) =>
        DeviceVisibility.IsShown(Typed(deviceType), ViewMode.Advanced).Should().Be(shown);

    [Theory]
    [InlineData(ViewMode.Basic)]
    [InlineData(ViewMode.Advanced)]
    public void The_household_can_opt_infrastructure_back_in_in_both_modes(ViewMode mode)
    {
        DeviceVisibility.IsShown(Typed("Coordinator", BasicTileVisibility.Shown), mode).Should().BeTrue();
        DeviceVisibility.IsShown(Typed("a-type-this-build-has-never-heard-of", BasicTileVisibility.Shown), mode).Should().BeTrue();
        DeviceVisibility.IsShown(Typed("Coordinator", BasicTileVisibility.Auto), mode).Should().BeFalse();
    }

    [Fact]
    public void Hidden_is_honoured_in_basic_only()
    {
        DeviceVisibility.IsShown(Typed("Light", BasicTileVisibility.Hidden), ViewMode.Basic).Should().BeFalse();
        DeviceVisibility.IsShown(Typed("Light", BasicTileVisibility.Hidden), ViewMode.Advanced).Should().BeTrue();
    }

    [Fact]
    public void The_household_preference_wins_over_the_category_in_basic()
    {
        DeviceVisibility.IsShown(Typed("Coordinator", BasicTileVisibility.Shown), ViewMode.Basic).Should().BeTrue();
        DeviceVisibility.IsShown(Typed("Light", BasicTileVisibility.Hidden), ViewMode.Basic).Should().BeFalse();
        DeviceVisibility.IsShown(Typed("Coordinator", BasicTileVisibility.Auto), ViewMode.Basic).Should().BeFalse();
        DeviceVisibility.IsShown(Typed("Light", BasicTileVisibility.Auto), ViewMode.Basic).Should().BeTrue();
    }

    [Fact]
    public void A_device_with_an_unrecognised_type_is_hidden_whatever_its_category_key_says()
    {
        var device = Typed("vendor-thing") with { CategoryKey = "Light" };

        DeviceVisibility.IsShown(device, ViewMode.Basic).Should().BeFalse();
    }

    private static FakeReeveApiClient Household(object? viewMode, params TypedDeviceSummaryResponse[] devices) => new()
    {
        MyPreferencesHandler = _ => Task.FromResult(Preferences(viewMode)),
        RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([TestData.CreateRoom(RoomId, "Salon", devices.Length)]),
        DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices),
    };

    [Fact]
    public async Task The_devices_list_in_basic_leaves_out_the_coordinator_and_the_phone_and_counts_the_room_without_them()
    {
        var light = Typed("Light");
        var api = Household(null, light, Typed("Coordinator"), Typed("Phone"));
        var sut = new HomeViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.InitializeAsync();

        sut.ViewMode.Should().Be(ViewMode.Basic);
        sut.AllDevices().Should().ContainSingle().Which.Id.Should().Be(light.Id);
        sut.VisibleDevices.Should().ContainSingle().Which.Id.Should().Be(light.Id);
        sut.RoomOptions.Select(o => o.Label).Should().Contain("Salon (1)", "the chip counts what the list shows");
    }

    [Fact]
    public async Task The_devices_list_in_advanced_leaves_out_the_coordinator_and_counts_the_room_without_it()
    {
        var api = Household("advanced", Typed("Light"), Typed("Coordinator"), Typed("Phone"));
        var sut = new HomeViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.InitializeAsync();

        sut.ViewMode.Should().Be(ViewMode.Advanced);
        sut.VisibleDevices.Should().HaveCount(2).And.NotContain(d => d.DeviceType == "Coordinator");
        sut.RoomOptions.Select(o => o.Label).Should().Contain("Salon (2)", "the chip counts what the list shows, not the server's total");
    }

    [Fact]
    public async Task Search_does_not_find_a_hidden_coordinator_in_advanced()
    {
        var hub = Typed("Coordinator") with { FriendlyName = "zigbee_router_slzb" };
        var api = Household("advanced", Typed("Light"), hub);
        var sut = new HomeViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sut.InitializeAsync();

        sut.SearchText = "zigbee_router";
        await sut.RefreshAsync(CancellationToken.None);

        sut.AllDevices().Should().NotContain(d => d.Id == hub.Id);
        sut.VisibleDevices.Should().BeEmpty();
    }

    [Fact]
    public async Task The_devices_list_honours_the_household_preference_in_both_directions()
    {
        var shownCoordinator = Typed("Coordinator", BasicTileVisibility.Shown);
        var hiddenLight = Typed("Light", BasicTileVisibility.Hidden);
        var plainLight = Typed("Light");
        var api = Household(null, shownCoordinator, hiddenLight, plainLight);
        var sut = new HomeViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.InitializeAsync();

        sut.VisibleDevices.Select(d => d.Id).Should().BeEquivalentTo([shownCoordinator.Id, plainLight.Id]);
    }

    [Fact]
    public async Task The_cached_list_is_filtered_by_the_last_known_mode_when_the_server_is_unreachable()
    {
        var light = Typed("Light");
        var cache = new FakeOfflineCacheStore
        {
            Dashboard = new DashboardSnapshot([TestData.CreateRoom(RoomId, "Salon", 2)], [light, Typed("Coordinator")], Now),
        };
        var api = new FakeReeveApiClient
        {
            MyPreferencesHandler = _ => throw new InvalidOperationException("offline"),
            DevicesHandler = _ => throw new InvalidOperationException("offline"),
        };
        var sut = new HomeViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()), cache, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.InitializeAsync();

        sut.IsUsingOfflineData.Should().BeTrue();
        sut.VisibleDevices.Should().ContainSingle().Which.Id.Should().Be(light.Id);
    }

    private static HomeDashboardViewModel Dashboard(FakeReeveApiClient api, params Guid[] favourites) => new(
        api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeDeviceUpdatesClient(), new FakeFavouritesService { Current = favourites.ToList() }, new FakeNavigator(),
        new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
        new ViewModeService(api), new FakeApiConfigurationStore(), () => Now);

    [Fact]
    public async Task Home_lists_what_basic_shows_but_summarises_every_device_as_the_web_does()
    {
        var hiddenLight = Typed("Light", BasicTileVisibility.Hidden);
        var devices = new[] { hiddenLight, Typed("Coordinator") };

        var basic = Dashboard(Household(null, devices), hiddenLight.Id);
        await basic.InitializeAsync();
        basic.ViewMode.Should().Be(ViewMode.Basic);
        basic.HasFavourites.Should().BeFalse("a favourite Basic hides is not listed");
        basic.Summary.Should().ContainSingle(stat => stat.Kind == HomeStatKind.Lights, "the summary counts the light Basic hides");

        var advanced = Dashboard(Household("advanced", devices), hiddenLight.Id);
        await advanced.InitializeAsync();
        advanced.ViewMode.Should().Be(ViewMode.Advanced);
        advanced.HasFavourites.Should().BeTrue();
        advanced.Summary.Should().ContainSingle(stat => stat.Kind == HomeStatKind.Lights);
    }

    [Fact]
    public async Task Home_reads_the_preferences_once_per_refresh_when_the_favourites_read_has_already_fetched_them()
    {
        var gets = 0;
        var api = Household("advanced", Typed("Light"));
        var counting = api.MyPreferencesHandler;
        api.MyPreferencesHandler = ct =>
        {
            Interlocked.Increment(ref gets);
            return counting(ct);
        };
        var viewMode = new ViewModeService(api);
        var favourites = new FavouritesService(api, TestLists.NoSavedFavourites(), viewMode);
        var sut = new HomeDashboardViewModel(
            api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeDeviceUpdatesClient(), favourites, new FakeNavigator(),
            new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
            viewMode,
            new FakeApiConfigurationStore(), () => Now, null, null, null);

        await sut.InitializeAsync();

        gets.Should().Be(1);
        sut.ViewMode.Should().Be(ViewMode.Advanced);
    }

    [Theory]
    [InlineData(false, ViewMode.Basic)]
    [InlineData(true, ViewMode.Advanced)]
    public async Task Home_offline_reads_the_preferences_once_and_keeps_the_mode_it_got(bool preferencesReachable, ViewMode expected)
    {
        var gets = 0;
        var api = Household("advanced", Typed("Light"));
        api.DevicesHandler = _ => throw new InvalidOperationException("offline");
        api.MyPreferencesHandler = _ =>
        {
            Interlocked.Increment(ref gets);
            return preferencesReachable
                ? Task.FromResult(Preferences("advanced"))
                : throw new InvalidOperationException("offline");
        };
        var viewMode = new ViewModeService(api);
        var sut = new HomeDashboardViewModel(
            api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeDeviceUpdatesClient(), new FavouritesService(api, TestLists.NoSavedFavourites(), viewMode), new FakeNavigator(),
            new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
            viewMode,
            new FakeApiConfigurationStore(), () => Now, null, null, null);

        await sut.InitializeAsync();

        gets.Should().Be(1, "a failed devices read must not trigger a second preferences GET");
        sut.ViewMode.Should().Be(expected);
    }

    [Fact]
    public async Task The_mode_is_forgotten_on_reset_and_a_fresh_read_is_skipped_only_while_recent()
    {
        var gets = 0;
        var api = new FakeReeveApiClient
        {
            MyPreferencesHandler = _ =>
            {
                gets++;
                return Task.FromResult(Preferences("advanced"));
            },
        };
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var sut = new ViewModeService(api, time);

        await sut.RefreshIfOlderThanAsync(TimeSpan.FromSeconds(10));
        await sut.RefreshIfOlderThanAsync(TimeSpan.FromSeconds(10));
        gets.Should().Be(1, "the second call finds the mode only just read");

        time.Advance(TimeSpan.FromSeconds(11));
        await sut.RefreshIfOlderThanAsync(TimeSpan.FromSeconds(10));
        gets.Should().Be(2);

        sut.Reset();
        sut.Current.Should().Be(ViewMode.Basic, "the next account starts from the default");
        await sut.RefreshIfOlderThanAsync(TimeSpan.FromSeconds(10));
        gets.Should().Be(3, "a reset forgets that the mode was ever read");
    }

    [Fact]
    public void Observing_a_preferences_bag_sets_the_mode_without_a_read()
    {
        var sut = new ViewModeService(new FakeReeveApiClient());

        sut.Observe(new Dictionary<string, object?> { ["viewMode"] = "advanced" });

        sut.Current.Should().Be(ViewMode.Advanced);
    }

    [Fact]
    public async Task A_service_shared_by_both_screens_carries_one_mode()
    {
        IViewModeService shared = new ViewModeService(Household("advanced", Typed("Light")));
        var api = Household("advanced", Typed("Light"), Typed("Coordinator"));
        var devices = new HomeViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), shared, null, null);

        await devices.InitializeAsync();

        shared.Current.Should().Be(ViewMode.Advanced, "the screen refreshes the one service the other screens read");
        devices.VisibleDevices.Should().ContainSingle();
    }
}
