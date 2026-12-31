using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;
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
        var vm = new HomeDashboardViewModel(CountingApi(() => reads.Hit()), TestLists.For(CountingApi(() => reads.Hit()), updates), new FakeOfflineCacheStore(), updates,
            new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(new FakeReeveApiClient()), new FakeApiConfigurationStore(), () => DateTimeOffset.UnixEpoch);

        updates.RaiseListRefreshDue();
        reads.Count.Should().Be(0, "nothing is on screen yet, and the first load reads fresh anyway");

        await vm.InitializeAsync();
        updates.ReplaceStream();
        updates.RaiseListRefreshDue();
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    [Fact]
    public async Task The_devices_tab_reloads_on_the_spread_list_refresh_but_not_before_its_first_load()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var vm = new HomeViewModel(CountingApi(() => reads.Hit()), TestLists.For(CountingApi(() => reads.Hit()), updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));

        updates.RaiseListRefreshDue();
        reads.Count.Should().Be(0);

        await vm.InitializeAsync();
        updates.ReplaceStream();
        updates.RaiseListRefreshDue();
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    private static FakeReeveApiClient HeldFirstReadApi(Reads reads, Task release)
    {
        var api = CountingApi(() => reads.Hit());
        var answer = api.DevicesHandler;
        api.DevicesHandler = async token =>
        {
            var result = await answer(token);
            if (reads.Count == 1)
            {
                await release;
            }

            return result;
        };
        return api;
    }

    [Fact]
    public async Task A_list_refresh_due_while_the_dashboard_loads_is_loaded_afterwards()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = HeldFirstReadApi(reads, release.Task);
        using var vm = Dashboard(api, TestLists.For(api, updates), updates);
        var load = vm.InitializeAsync();
        await reads.ReachedAsync(1);

        updates.ReplaceStream();
        updates.RaiseListRefreshDue();
        release.SetResult();
        await load;
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_list_refresh_due_while_the_devices_tab_loads_is_loaded_afterwards()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = HeldFirstReadApi(reads, release.Task);
        using var vm = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        var load = vm.InitializeAsync();
        await reads.ReachedAsync(1);

        updates.ReplaceStream();
        updates.RaiseListRefreshDue();
        release.SetResult();
        await load;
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
    public async Task Home_and_devices_refreshing_together_make_one_request()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = CountingApi(() => reads.Hit());
        var answer = api.DevicesHandler;
        var list = TestLists.For(api, updates);
        using var dashboard = Dashboard(api, list, updates);
        using var devices = new HomeViewModel(api, list, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        await dashboard.InitializeAsync();
        await devices.InitializeAsync();
        reads.Count.Should().Be(1);
        api.DevicesHandler = async token =>
        {
            var result = await answer(token);
            await release.Task;
            return result;
        };

        updates.RaiseResynchronised();
        reads.Count.Should().Be(1, "the lists wait for the spread refresh, so every phone does not reload at once");
        updates.RaiseListRefreshDue();
        release.SetResult();
        await reads.ReachedAsync(2);

        reads.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_refresh_on_one_screen_updates_the_other()
    {
        var reads = new Reads();
        var updates = new FakeDeviceUpdatesClient();
        var deviceId = Guid.NewGuid();
        var name = "Old";
        var api = new FakeReeveApiClient
        {
            DevicesHandler = _ =>
            {
                reads.Hit();
                return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                    [TestData.CreateTypedDeviceSummary(deviceId, null, null, null, null) with { FriendlyName = name }]);
            },
        };
        var list = TestLists.For(api, updates);
        using var dashboard = Dashboard(api, list, updates);
        using var devices = new HomeViewModel(api, list, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        await dashboard.InitializeAsync();
        await devices.InitializeAsync();

        name = "New";
        await dashboard.TryAgainCommand.ExecuteAsync(null);

        reads.Count.Should().Be(2, "trying again asks the server even while the held list is current");
        devices.VisibleDevices.Should().ContainSingle().Which.FriendlyName.Should().Be("New");
        dashboard.UnsortedDevices.Should().ContainSingle().Which.Name.Should().Be("New");
    }

    private static HomeDashboardViewModel Dashboard(FakeReeveApiClient api, DeviceList list, FakeDeviceUpdatesClient updates) => new(
        api, list, new FakeOfflineCacheStore(), updates, new FakeFavouritesService(), new FakeNavigator(),
        new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
        new ViewModeService(new FakeReeveApiClient()), new FakeApiConfigurationStore(), () => DateTimeOffset.UnixEpoch);

    [Fact]
    public void Disposing_a_screen_stops_it_listening_for_resyncs()
    {
        var updates = new FakeDeviceUpdatesClient();
        var screens = new IDisposable[]
        {
            new HomeDashboardViewModel(CountingApi(() => { }), TestLists.For(CountingApi(() => { }), updates), new FakeOfflineCacheStore(), updates,
                new FakeFavouritesService(), new FakeNavigator(), new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(), new ViewModeService(new FakeReeveApiClient()), new FakeApiConfigurationStore(), () => DateTimeOffset.UnixEpoch),
            new HomeViewModel(CountingApi(() => { }), TestLists.For(CountingApi(() => { }), updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient())),
            new DeviceDetailViewModel(new FakeReeveApiClient(), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient())),
        };
        updates.ResynchronisedSubscriberCount.Should().Be(1, "the device sheet re-reads its one device at once");
        updates.ListRefreshDueSubscriberCount.Should().Be(2, "a guard that starts at zero proves nothing");

        foreach (var screen in screens)
        {
            screen.Dispose();
        }

        updates.ResynchronisedSubscriberCount.Should().Be(0);
        updates.ListRefreshDueSubscriberCount.Should().Be(0);
    }
}
