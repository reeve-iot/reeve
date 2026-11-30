using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ResynchronisedReloadTests
{
    private sealed class Reads
    {
        private readonly object sync = new();
        private readonly List<Guid> ids = [];
        private readonly List<(int Count, TaskCompletionSource Source)> waiters = [];

        public int Count
        {
            get
            {
                lock (sync)
                {
                    return ids.Count;
                }
            }
        }

        public IReadOnlyList<Guid> Ids
        {
            get
            {
                lock (sync)
                {
                    return [.. ids];
                }
            }
        }

        public void Hit(Guid id = default)
        {
            lock (sync)
            {
                ids.Add(id);
                foreach (var waiter in waiters.Where(waiter => waiter.Count <= ids.Count))
                {
                    waiter.Source.TrySetResult();
                }
            }
        }

        public Task ReachedAsync(int count)
        {
            lock (sync)
            {
                if (ids.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((count, source));
                return source.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static FakeReeveApiClient CountingApi(Action onDevicesRead) => new()
    {
        DevicesHandler = _ =>
        {
            onDevicesRead();
            return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                [TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, "Kitchen", null, "Lights")]);
        },
        MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse([], new Dictionary<string, object?>())),
    };

    [Fact]
    public async Task The_dashboard_reloads_on_the_spread_list_refresh_but_not_before_its_first_load()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var vm = new HomeDashboardViewModel(CountingApi(() => reads.Hit()), new FakeOfflineCacheStore(), updates,
            new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(new FakeReeveApiClient()), new FakeApiConfigurationStore(), () => DateTimeOffset.UnixEpoch);

        updates.RaiseListRefreshDue();
        reads.Count.Should().Be(0, "nothing is on screen yet, and the first load reads fresh anyway");

        await vm.InitializeAsync();
        updates.RaiseListRefreshDue();
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    [Fact]
    public async Task The_devices_tab_reloads_on_the_spread_list_refresh_but_not_before_its_first_load()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var vm = new HomeViewModel(CountingApi(() => reads.Hit()), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));

        updates.RaiseListRefreshDue();
        reads.Count.Should().Be(0);

        await vm.InitializeAsync();
        updates.RaiseListRefreshDue();
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    [Fact]
    public async Task Favourites_reload_on_the_spread_list_refresh_but_not_before_their_first_load()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var api = CountingApi(() => reads.Hit());
        var vm = new FavoritesViewModel(api, new FakeNavigator(), updates, new ViewModeService(api));

        updates.RaiseListRefreshDue();
        reads.Count.Should().Be(0);

        await vm.InitializeAsync();
        updates.RaiseListRefreshDue();
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    [Fact]
    public async Task The_device_sheet_re_reads_its_device_after_a_resync()
    {
        var deviceId = Guid.NewGuid();
        var reads = new Reads();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) =>
            {
                reads.Hit(id);
                return Task.FromResult(TestData.CreateDeviceDetail(id));
            },
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var updates = new FakeDeviceUpdatesClient();
        var vm = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));

        updates.RaiseResynchronised();
        reads.Count.Should().Be(0, "no device is open");

        await vm.LoadAsync(deviceId);
        updates.RaiseResynchronised();
        await reads.ReachedAsync(2);

        reads.Ids.Should().Equal(deviceId, deviceId);
    }

    [Fact]
    public async Task A_resync_alone_does_not_reload_the_list_screens()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var dashboard = new HomeDashboardViewModel(CountingApi(() => reads.Hit()), new FakeOfflineCacheStore(), updates,
            new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(new FakeReeveApiClient()), new FakeApiConfigurationStore(), () => DateTimeOffset.UnixEpoch);
        var devices = new HomeViewModel(CountingApi(() => reads.Hit()), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        var favouritesApi = CountingApi(() => reads.Hit());
        var favourites = new FavoritesViewModel(favouritesApi, new FakeNavigator(), updates, new ViewModeService(favouritesApi));
        await dashboard.InitializeAsync();
        await devices.InitializeAsync();
        await favourites.InitializeAsync();
        var afterFirstLoads = reads.Count;

        updates.RaiseResynchronised();
        reads.Count.Should().Be(afterFirstLoads, "the lists wait for the spread refresh, so every phone does not reload at once");

        updates.RaiseListRefreshDue();
        await reads.ReachedAsync(afterFirstLoads + 3);

        reads.Count.Should().Be(afterFirstLoads + 3, "only the spread list refresh reloads a list, once per screen");
    }

    [Fact]
    public void Disposing_a_screen_stops_it_listening_for_resyncs()
    {
        var updates = new FakeDeviceUpdatesClient();
        var screens = new IDisposable[]
        {
            new HomeDashboardViewModel(CountingApi(() => { }), new FakeOfflineCacheStore(), updates,
                new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(new FakeReeveApiClient()), new FakeApiConfigurationStore(), () => DateTimeOffset.UnixEpoch),
            new HomeViewModel(CountingApi(() => { }), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient())),
            new FavoritesViewModel(CountingApi(() => { }), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient())),
            new DeviceDetailViewModel(new FakeReeveApiClient(), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient())),
        };
        updates.ResynchronisedSubscriberCount.Should().Be(1, "the device sheet re-reads its one device at once");
        updates.ListRefreshDueSubscriberCount.Should().Be(3, "a guard that starts at zero proves nothing");

        foreach (var screen in screens)
        {
            screen.Dispose();
        }

        updates.ResynchronisedSubscriberCount.Should().Be(0);
        updates.ListRefreshDueSubscriberCount.Should().Be(0);
    }
}
