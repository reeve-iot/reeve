using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using static Reeve.Mobile.Tests.SystemControlsFeedFixtures;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceSummaryPatchTests
{
    private static readonly DateTimeOffset Captured = new(2026, 7, 25, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Pushed = new(2026, 7, 25, 9, 30, 0, TimeSpan.Zero);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> BothOff() => State(
        ("outlet.channels[1].isOn", Toggle(false)),
        ("outlet.channels[2].isOn", Toggle(false)));

    [Fact]
    public void A_state_push_keeps_the_cached_descriptor()
    {
        var cached = TwoGangOutlet(channelsAreCritical: true, capturedAtUtc: Captured);
        var e = StateEvent(cached, canonicalState: BothOff(), capturedAtUtc: Pushed);

        var merged = DeviceSummaryPatch.Apply(cached, e);

        merged.AvailabilityDescriptor.Should().BeSameAs(
            cached.AvailabilityDescriptor,
            "a state push says nothing about the definition — never that the device lost its capabilities");
        merged.AvailabilityDescriptor!.Capabilities.Should().ContainSingle().Which.IsCritical.Should().BeTrue();
        merged.AvailabilityDescriptor.Capabilities.Single().ChannelLabels.Should().HaveCount(2);

        merged.CanonicalState.Should().BeSameAs(e.CanonicalState);
        merged.CapturedAtUtc.Should().Be(Pushed);
        merged.LastSeenAtUtc.Should().Be(Pushed);
    }

    [Fact]
    public void A_definition_replaces_the_cached_descriptor_and_type()
    {
        var cached = TwoGangOutlet(channelsAreCritical: false, capturedAtUtc: Captured);
        var reOverlaid = TwoGangOutlet(channelsAreCritical: true).AvailabilityDescriptor;
        var e = new DeviceDefinitionChangedEvent(cached.Id, "Switch", reOverlaid, []);

        var merged = DeviceSummaryPatch.Apply(cached, e);

        merged.AvailabilityDescriptor.Should().BeSameAs(reOverlaid);
        merged.AvailabilityDescriptor!.Capabilities.Single().IsCritical.Should().BeTrue();
        merged.DeviceType.Should().Be("Switch");
        merged.CapturedAtUtc.Should().Be(Captured);
        merged.CanonicalState.Should().BeSameAs(cached.CanonicalState);
    }

    [Fact]
    public void A_definition_with_no_descriptor_clears_the_cached_one()
    {
        var cached = TwoGangOutlet(channelsAreCritical: true, capturedAtUtc: Captured);

        var merged = DeviceSummaryPatch.Apply(cached, new DeviceDefinitionChangedEvent(cached.Id, cached.DeviceType, null, []));

        merged.AvailabilityDescriptor.Should().BeNull();
    }

    [Fact]
    public void An_availability_push_changes_only_availability_and_the_capture_time()
    {
        var cached = TwoGangOutlet(capturedAtUtc: Captured);
        var e = new DeviceAvailabilityChangedEvent(cached.Id, "offline", Pushed);

        var merged = DeviceSummaryPatch.Apply(cached, e);

        merged.Availability.Should().Be("offline");
        merged.CapturedAtUtc.Should().Be(Pushed);
        merged.AvailabilityDescriptor.Should().BeSameAs(cached.AvailabilityDescriptor);
        merged.CanonicalState.Should().BeSameAs(cached.CanonicalState);
        merged.Freshness.Should().Be(cached.Freshness, "the availability event carries no freshness");
    }

    [Fact]
    public void Apply_never_mutates_the_input_instance()
    {
        var cached = TwoGangOutlet(channelsAreCritical: true, capturedAtUtc: Captured);
        var descriptor = cached.AvailabilityDescriptor;
        var state = cached.CanonicalState;

        var afterState = DeviceSummaryPatch.Apply(
            cached, StateEvent(cached, canonicalState: BothOff(), capturedAtUtc: Pushed));
        var afterAvailability = DeviceSummaryPatch.Apply(
            cached, new DeviceAvailabilityChangedEvent(cached.Id, "offline", Pushed));

        afterState.Should().NotBeSameAs(cached);
        afterAvailability.Should().NotBeSameAs(cached);

        cached.AvailabilityDescriptor.Should().BeSameAs(descriptor);
        cached.CanonicalState.Should().BeSameAs(state);
        cached.CapturedAtUtc.Should().Be(Captured);
        cached.Availability.Should().Be("online");
        cached.CanonicalState!["outlet.channels[1].isOn"]!.Toggle.Should().BeTrue(
            "the feed re-projects on a background pump while the UI thread may be reading the same instance");
    }

    [Fact]
    public void Apply_refuses_a_null_cached_summary_or_a_null_event()
    {
        var cached = TwoGangOutlet();
        var stateEvent = StateEvent(cached);

        ((Action)(() => DeviceSummaryPatch.Apply(null!, stateEvent))).Should().Throw<ArgumentNullException>();
        ((Action)(() => DeviceSummaryPatch.Apply(cached, (DeviceStateChangedEvent)null!)))
            .Should().Throw<ArgumentNullException>();
        ((Action)(() => DeviceSummaryPatch.Apply(cached, (DeviceAvailabilityChangedEvent)null!)))
            .Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task HomeDashboardViewModel_keeps_the_gang_list_across_a_state_push()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var favourites = new FakeFavouritesService { Current = [OutletId] };
        var outlet = TwoGangOutlet(channelsAreCritical: true, capturedAtUtc: Captured);
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([outlet]);

        var vm = new HomeDashboardViewModel(
            api, TestLists.For(api, updates),
            new FakeOfflineCacheStore(),
            updates,
            favourites,
            new FakeNavigator(),
            new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
            new ViewModeService(api),
            new FakeApiConfigurationStore(),
            () => Pushed);
        await vm.InitializeAsync();

        vm.Favourites.Should().ContainSingle().Which.Tile.GangCount.Should().Be(2);

        updates.RaiseDeviceStateChanged(
            StateEvent(outlet, canonicalState: BothOff(), capturedAtUtc: Pushed));

        var tile = vm.Favourites.Should().ContainSingle().Subject;
        tile.Tile.GangCount.Should().Be(
            2,
            "a state push must not overwrite it, so the two-gang socket's " +
            "tile lost its gang dividers on the first push that re-declared nothing");
        tile.Tile.Visual.Should().Be(DeviceTileVisualState.Off, "the pushed canonical values still apply");
    }

    [Fact]
    public async Task HomeViewModel_keeps_the_descriptor_and_its_critical_flag_across_a_state_push()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var outlet = TwoGangOutlet(channelsAreCritical: true, capturedAtUtc: Captured);
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([outlet]);

        var vm = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await vm.InitializeAsync();

        vm.AllDevices().Should().ContainSingle();

        updates.RaiseDeviceStateChanged(
            StateEvent(outlet, canonicalState: BothOff(), capturedAtUtc: Pushed));

        var merged = vm.AllDevices().Single();
        merged.CapturedAtUtc.Should().Be(Pushed, "the push was applied");
        merged.AvailabilityDescriptor.Should().NotBeNull(
            "a push must not blank the descriptor, which would drop the gang list AND disable the " +
            "critical gate for every device on the Devices screen until the next full refresh");
        merged.AvailabilityDescriptor!.Capabilities.Single().IsCritical.Should().BeTrue();
        merged.AvailabilityDescriptor.Capabilities.Single().ChannelLabels.Should().HaveCount(2);
    }

    [Fact]
    public async Task HomeViewModel_asks_for_confirmation_once_a_definition_makes_a_capability_critical()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var outlet = TwoGangOutlet(channelsAreCritical: false, capturedAtUtc: Captured);
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([outlet]);
        using var vm = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await vm.InitializeAsync();
        TileToggle.Build(vm.AllDevices().Single()).Should().NotBeNull();

        updates.RaiseDeviceDefinitionChanged(DefinitionEvent(TwoGangOutlet(channelsAreCritical: true)));

        TileToggle.Build(vm.AllDevices().Single()).Should().BeNull();
        vm.AllDevices().Single().AvailabilityDescriptor!.Capabilities.Single().IsCritical.Should().BeTrue();
    }

    [Fact]
    public async Task HomeDashboardViewModel_redraws_the_tile_from_a_definition()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var outlet = TwoGangOutlet(channelsAreCritical: false, capturedAtUtc: Captured);
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([outlet]);
        api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([]);
        var favourites = new FakeFavouritesService { Current = [outlet.Id] };
        using var vm = new HomeDashboardViewModel(
            api, TestLists.For(api, updates), new FakeOfflineCacheStore(), updates, favourites, new FakeNavigator(),
            new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
            new ViewModeService(api),
            new FakeApiConfigurationStore(),
            () => Pushed);
        await vm.InitializeAsync();

        updates.RaiseDeviceDefinitionChanged(new DeviceDefinitionChangedEvent(outlet.Id, outlet.DeviceType, null, []));

        vm.Favourites.Should().ContainSingle().Which.Tile.GangCount.Should().Be(0);
    }

    [Fact]
    public async Task A_definition_of_a_device_that_is_not_listed_changes_neither_list()
    {
        var api = new FakeReeveApiClient();
        var updates = new FakeDeviceUpdatesClient();
        var outlet = TwoGangOutlet(channelsAreCritical: false, capturedAtUtc: Captured);
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([outlet]);
        api.RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([]);
        var favourites = new FakeFavouritesService { Current = [outlet.Id] };
        using var dashboard = new HomeDashboardViewModel(
            api, TestLists.For(api, updates), new FakeOfflineCacheStore(), updates, favourites, new FakeNavigator(),
            new ScriptedBabyMonitorApiClient(TimeProvider.System), new RecordingBabyMonitorSessions(), new FakeBabyMonitorShortcut(),
            new ViewModeService(api),
            new FakeApiConfigurationStore(),
            () => Pushed);
        using var devices = new HomeViewModel(api, TestLists.For(api, updates), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await dashboard.InitializeAsync();
        await devices.InitializeAsync();

        updates.RaiseDeviceDefinitionChanged(new DeviceDefinitionChangedEvent(Guid.NewGuid(), outlet.DeviceType, null, []));

        dashboard.Favourites.Should().ContainSingle().Which.Tile.GangCount.Should().Be(2);
        devices.AllDevices().Should().ContainSingle().Which.AvailabilityDescriptor.Should().BeSameAs(outlet.AvailabilityDescriptor);
    }

    [Fact]
    public void A_state_push_with_no_canonical_state_keeps_the_cached_one_and_the_device_stays_available()
    {
        var cached = TwoGangOutlet(channelsAreCritical: false, capturedAtUtc: Captured);
        var e = StateEvent(cached, capturedAtUtc: Pushed) with { CanonicalState = null };

        var merged = DeviceSummaryPatch.Apply(cached, e);

        merged.CanonicalState.Should().BeSameAs(cached.CanonicalState, "a frame that carries none says nothing about the state");
        merged.CapturedAtUtc.Should().Be(Pushed);
        DeviceReachability.IsUnreachable(merged).Should().BeFalse("a standby source's report must not make the device Unavailable");
    }

    [Fact]
    public void A_state_push_with_canonical_state_replaces_it()
    {
        var cached = TwoGangOutlet(channelsAreCritical: false, capturedAtUtc: Captured);
        var e = StateEvent(cached, canonicalState: BothOff(), capturedAtUtc: Pushed);

        DeviceSummaryPatch.Apply(cached, e).CanonicalState.Should().BeSameAs(e.CanonicalState);
    }
}
