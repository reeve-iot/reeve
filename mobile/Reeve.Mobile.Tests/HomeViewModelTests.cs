using System.Collections.Specialized;
using System.Net;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class HomeViewModelTests
{
    private static FakeReeveApiClient TwoRoomApi(Guid kitchenId, Guid livingId)
        => new()
        {
            RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(
            [
                TestData.CreateRoom(kitchenId, "Kitchen", 1),
                TestData.CreateRoom(livingId, "Living room", 2),
            ]),
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), kitchenId, "Kitchen", null, null),
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), livingId, "Living room", null, null),
            ]),
        };

    [Fact]
    public async Task InitializeAsync_applies_the_pending_room_preselect_before_the_first_load()
    {
        var kitchenId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var livingId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var filter = new DevicesFilterState { PendingRoomId = kitchenId };
        var sut = new HomeViewModel(TwoRoomApi(kitchenId, livingId), TestLists.For(TwoRoomApi(kitchenId, livingId), new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()), null, filter);

        await sut.InitializeAsync();

        sut.SelectedRoomId.Should().Be(kitchenId.ToString(), "the pending Home→Devices room must pre-select that room");
        sut.VisibleDevices.Should().NotBeEmpty().And.OnlyContain(d => d.RoomId == kitchenId, "the initial render must be filtered to the chosen room, not the full list");
        filter.PendingRoomId.Should().BeNull("the pending carrier must be cleared once consumed");
    }

    [Fact]
    public async Task OnHostTabActivated_reapplies_a_new_pending_room_on_a_repeat_tap()
    {
        var kitchenId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var livingId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var filter = new DevicesFilterState { PendingRoomId = kitchenId };
        var sut = new HomeViewModel(TwoRoomApi(kitchenId, livingId), TestLists.For(TwoRoomApi(kitchenId, livingId), new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()), null, filter);
        var activation = (IHostTabActivation)sut;

        await sut.InitializeAsync();
        sut.SelectedRoomId.Should().Be(kitchenId.ToString());

        filter.PendingRoomId = livingId;
        activation.OnHostTabActivated();

        sut.SelectedRoomId.Should().Be(livingId.ToString(), "a repeat activation must re-consume the newly pending room, not stay latched on the first");
        sut.VisibleDevices.Should().NotBeEmpty().And.OnlyContain(d => d.RoomId == livingId);
        filter.PendingRoomId.Should().BeNull();
    }

    [Fact]
    public async Task OnHostTabActivated_without_a_pending_room_keeps_the_current_selection()
    {
        var kitchenId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var livingId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var filter = new DevicesFilterState();
        var sut = new HomeViewModel(TwoRoomApi(kitchenId, livingId), TestLists.For(TwoRoomApi(kitchenId, livingId), new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()), null, filter);

        await sut.InitializeAsync();
        sut.SelectedRoomId = livingId.ToString();

        ((IHostTabActivation)sut).OnHostTabActivated();

        sut.SelectedRoomId.Should().Be(livingId.ToString(), "no pending room must not clear a session chip selection");
    }

    [Fact]
    public async Task Live_device_state_push_updates_the_row_in_place_without_resetting_the_list()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                [TestData.CreateTypedDeviceSummary(deviceId, null, null, null, null)]),
        };
        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);
        sut.VisibleDevices.Should().ContainSingle();

        var actions = new List<NotifyCollectionChangedAction>();
        sut.VisibleDevices.CollectionChanged += (_, e) => actions.Add(e.Action);

        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Stale"));

        actions.Should().NotContain(NotifyCollectionChangedAction.Reset, "a live push must not rebuild the whole list");
        actions.Should().Contain(NotifyCollectionChangedAction.Replace);
        sut.VisibleDevices.Single().Freshness.Should().Be("Stale");
    }

    [Fact]
    public async Task RefreshAsync_prunes_the_device_cache_to_the_live_device_ids()
    {
        var liveId1 = Guid.NewGuid();
        var liveId2 = Guid.NewGuid();
        var staleId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient
        {
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<Reeve.Contracts.TypedDeviceSummaryResponse>>(
            [
                TestData.CreateTypedDeviceSummary(liveId1, null, null, null, null),
                TestData.CreateTypedDeviceSummary(liveId2, null, null, null, null),
            ]),
        };
        var cache = new FakeOfflineCacheStore();
        cache.Devices[staleId] = new DeviceSnapshot(staleId, TestData.CreateDeviceDetail(staleId), TestData.CreateHistory(staleId), DateTimeOffset.UtcNow);
        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), cache, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));

        await sut.RefreshAsync(CancellationToken.None);

        cache.LastPruneKeepIds.Should().BeEquivalentTo(new[] { liveId1, liveId2 });
        cache.Devices.Should().NotContainKey(staleId, "a device that is no longer live must be pruned from the cache");
    }

    [Fact]
    public async Task RefreshAsync_should_filter_devices_by_room_and_search()
    {
        var livingRoomId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var kitchenId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var lightsId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var climateId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<Reeve.Contracts.RoomResponse>>([
                TestData.CreateRoom(livingRoomId, "Living room", 1),
                TestData.CreateRoom(kitchenId, "Kitchen", 1)
            ]),
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<Reeve.Contracts.TypedDeviceSummaryResponse>>([
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), livingRoomId, "Living room", lightsId, "Lights"),
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), kitchenId, "Kitchen", climateId, "Climate")
            ])
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);
        sut.SelectedRoomId = livingRoomId.ToString();
        sut.SearchText = "Device";

        sut.VisibleDevices.Should().HaveCount(1);
        sut.VisibleDevices.Single().RoomName.Should().Be("Living room");
        sut.IsUsingOfflineData.Should().BeFalse();
        sut.CategoryOptions.Should().HaveCount(3);
        sut.CategoryOptions.Select(option => option.Value).Should().Contain([lightsId.ToString(), climateId.ToString()]);
    }

    [Fact]
    public async Task RefreshAsync_should_fall_back_to_cached_dashboard_when_api_fails()
    {
        var cachedDevice = TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, null, null, null);
        var cache = new FakeOfflineCacheStore
        {
            Dashboard = new DashboardSnapshot([], [cachedDevice], DateTimeOffset.UtcNow.AddMinutes(-10))
        };
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ => throw new InvalidOperationException("offline"),
            DevicesHandler = _ => throw new InvalidOperationException("offline")
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), cache, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.IsUsingOfflineData.Should().BeTrue();
        sut.VisibleDevices.Should().ContainSingle().Which.Id.Should().Be(cachedDevice.Id);
    }

    [Fact]
    public async Task InitializeAsync_should_only_load_once_and_open_selected_device()
    {
        var device = TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, null, null, null);
        var navigator = new FakeNavigator();
        var roomsCalls = 0;
        var devicesCalls = 0;
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ =>
            {
                roomsCalls++;
                return Task.FromResult<IReadOnlyCollection<Reeve.Contracts.RoomResponse>>([]);
            },
            DevicesHandler = _ =>
            {
                devicesCalls++;
                return Task.FromResult<IReadOnlyCollection<Reeve.Contracts.TypedDeviceSummaryResponse>>([device]);
            }
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), navigator, new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.InitializeAsync();
        await sut.InitializeAsync();
        await sut.OpenDeviceCommand.ExecuteAsync(device);

        roomsCalls.Should().Be(1);
        devicesCalls.Should().Be(1);
        navigator.LastRoute.Should().Be("device");
        navigator.LastDeviceId.Should().Be(device.Id);
    }

    [Fact]
    public async Task RefreshAsync_should_surface_the_live_error_when_no_cache_is_available()
    {
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ => throw new InvalidOperationException("offline")
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.IsUsingOfflineData.Should().BeFalse();
        sut.VisibleDevices.Should().BeEmpty();
        sut.StatusMessage.Should().Be("offline");
    }

    [Fact]
    public async Task RefreshAsync_fetches_rooms_and_devices_each_exactly_once()
    {
        var roomsCalls = 0;
        var devicesCalls = 0;
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ =>
            {
                roomsCalls++;
                return Task.FromResult<IReadOnlyCollection<RoomResponse>>([]);
            },
            DevicesHandler = _ =>
            {
                devicesCalls++;
                return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                    [TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, null, null, null)]);
            },
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        roomsCalls.Should().Be(1);
        devicesCalls.Should().Be(1);
    }

    [Fact]
    public async Task RefreshAsync_tolerates_a_rooms_403_and_still_shows_devices_grouped_by_room_name()
    {
        var kitchenId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var livingId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ => throw new ApiException((int)HttpStatusCode.Forbidden, "Forbidden"),
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), kitchenId, "Kitchen", null, null),
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), livingId, "Living room", null, null),
            ]),
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.IsUsingOfflineData.Should().BeFalse("a rooms 403 must not fall back to offline cache");
        sut.VisibleDevices.Should().HaveCount(2, "the device list survives a rooms 403");
        sut.RoomOptions.Select(option => option.Value)
            .Should().Contain([kitchenId.ToString(), livingId.ToString()]);
        sut.RoomOptions.Select(option => option.Label).Should().Contain(label => label.Contains("Kitchen"));
    }

    [Fact]
    public async Task RefreshAsync_still_falls_back_to_error_on_a_generic_rooms_failure_even_when_devices_succeed()
    {
        var apiClient = new FakeReeveApiClient
        {
            RoomsHandler = _ => throw new InvalidOperationException("offline"),
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                [TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, null, null, null)]),
        };

        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.IsUsingOfflineData.Should().BeFalse();
        sut.VisibleDevices.Should().BeEmpty("a generic rooms failure discards the refresh, unlike a 403");
        sut.StatusMessage.Should().Be("offline");
    }

    [Fact]
    public async Task AddDevice_opens_the_pairing_screen()
    {
        var navigator = new FakeNavigator();
        var sut = new HomeViewModel(new FakeReeveApiClient(), TestLists.For(new FakeReeveApiClient(), new FakeDeviceUpdatesClient()), new FakeOfflineCacheStore(), navigator, new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));

        await sut.AddDeviceCommand.ExecuteAsync(null);

        navigator.OnboardingNavigations.Should().Be(1);
    }
}
